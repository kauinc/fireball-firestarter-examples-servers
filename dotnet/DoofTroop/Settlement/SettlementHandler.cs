using System;
using System.Linq;
using System.Threading.Tasks;
using DoofTroop.Wallet;
using DoofTroop.Auth;
using DoofTroop.Betting;
using DoofTroop.Cancel;
using DoofTroop.Lock;
using DoofTroop.Messages;
using DoofTroop.Paytable;
using DoofTroop.Supabase;
using Fireball.Fireworks;
using Fireball.Fireworks.Core;
using Fireball.Fireworks.IntegrationModule;
using Fireball.Fireworks.Models;
using Microsoft.Extensions.Logging;

namespace DoofTroop.Settlement
{
    public interface ISettlementHandler
    {
        Task<MessageResult> SettleRound(SettleRoundRequest message);
        Task<MessageResult> OnWinConfirmed(IntegrationWinningPaid message);
        Task<MessageResult> OnWinRejected(ErrorMessage message);
    }

    public class SettlementHandler : ISettlementHandler
    {
        private readonly IFireballLogger _logger;
        private readonly IFireworks _fireworks;
        private readonly IWalletStore _wallet;
        private readonly ISupabaseRoundsClient _rounds;
        private readonly IPaytableService _paytable;
        private readonly ILockHandler _lockHandler;
        private readonly ICancelHandler _cancel;

        public SettlementHandler(
            ILogger<SettlementHandler> logger,
            IFireworks fireworks,
            ISupabaseRoundsClient rounds,
            IPaytableService paytable,
            ILockHandler lockHandler,
            ICancelHandler cancel, IWalletStore wallet = null)
        {
            _logger = new FireballLogger(nameof(SettlementHandler), logger);
            _fireworks = fireworks;
            _wallet = wallet ?? new FireworksWalletStore(fireworks);
            _rounds = rounds;
            _paytable = paytable;
            _lockHandler = lockHandler;
            _cancel = cancel;
        }

        public async Task<MessageResult> SettleRound(SettleRoundRequest message)
        {
            if (string.IsNullOrWhiteSpace(message.RoundId))
            {
                return await Reject(message, "roundId is required.");
            }

            var state = await _wallet.Load(message.GameSession) ?? new GameState();
            var bindError = SessionGuard.ValidateRoundAndApply(state, message);
            if (bindError != null)
            {
                return await Reject(message, bindError);
            }

            if (state.RecoveryRefundRoundId == message.RoundId)
                return await Reject(message, "Recovery has committed this round to a refund.");

            if (state.CurrentRoundId == message.RoundId
                && state.WalletPhase == Constants.WalletPhase.Settled
                && state.LastSettlement != null)
            {
                _logger.Log($"Idempotent settle replay for round {message.RoundId}");
                return await _fireworks.SendMessageToClient(
                    new SettleResultResponse(
                        message,
                        state.LastSettlement,
                        state.WalletPhase,
                        state.Balance));
            }

            if (state.CurrentRoundId == message.RoundId
                && state.WalletPhase == Constants.WalletPhase.Paying)
            {
                return MessageResult.SuccessResult("Awaiting payment confirmation.", message.ActionId);
            }

            if (state.WalletPhase == Constants.WalletPhase.Rejected
                && state.CurrentRoundId == message.RoundId)
            {
                return await Reject(message, "No locked bets вЂ” place-bet was rejected.");
            }

            if (state.CurrentRoundId != message.RoundId
                || state.WalletPhase != Constants.WalletPhase.Locked
                || state.LockedBets == null
                || state.LockedBets.Count == 0)
            {
                return await Reject(message, "No locked bets for this round.");
            }

            if (string.IsNullOrWhiteSpace(state.OperatorBetId)
                || state.FireworksBetId == null || state.FireworksRoundId == null)
                return await Reject(message, "Original stake identifiers are unavailable.");

            var round = await _rounds.GetRoundByIdAsync(message.RoundId);
            if (round == null)
            {
                return await Reject(message, "Round not found in Supabase.");
            }

            var channelError = RoundAccess.ValidateChannel(round);
            if (channelError != null)
            {
                return await Reject(message, channelError);
            }

            if (round.IsCancelled())
            {
                _logger.Log($"Settle on CANCELLED round={message.RoundId}; routing to cancel.");
                return await Reject(message, "Race was cancelled before payout.");
            }

            if (!round.IsReadyToSettle())
            {
                return await Reject(message, "Official result is not ready for settlement.");
            }

            var official = round.PlacementIndexes();
            if (official == null || official.Count < 3)
            {
                return await Reject(message, "Official placements are missing or invalid.");
            }

            var winners = _paytable.WinnersFromPlacements(official.Cast<object>().ToList());
            if (winners == null)
            {
                return await Reject(message, "Unable to decode podium winners.");
            }

            var settlement = _paytable.ResolveBetOutcomes(
                state.LockedBets,
                winners,
                state.ComboPick,
                state.CrazyComboPicks);
            settlement.RoundId = message.RoundId;
            settlement.OfficialPlacements = official.ToArray();

            var winRgs = BetMode.ToRgsAmount(message, settlement.TotalWin);
            if (winRgs > 0 && !BetMode.IsCoins(message)
                && message.GetServerVariables<ServerVars>()?.exposure_max is > 0
                && BetMode.ExposureCurrencyRate(message) <= 0)
            {
                return await Reject(message, "Required payout limits are unavailable.");
            }
            var (cappedWin, wasCapped) = BetMode.ApplyExposureCap(message, winRgs);
            if (wasCapped)
            {
                _logger.LogWarning(
                    $"MaxExposure capped round={message.RoundId} winRgs={winRgs} -> {cappedWin} currency={message.Currency}");
                winRgs = cappedWin;
                settlement.TotalWin = BetMode.FromRgsAmount(message, winRgs);
            }

            // Claim Paying BEFORE PayWin so parallel settles lose the race.
            state.LastSettlement = settlement;
            state.LastActionId = message.ActionId;
            state.SettleActionId = message.ActionId;
            state.PendingWinCents = winRgs;
            state.LastWinId = Guid.NewGuid();
            state.RoundStatusSnapshot = round.Status;
            state.WalletPhase = Constants.WalletPhase.Paying;
            state.OperationStartedAt = DateTimeOffset.UtcNow;
            if (!await _wallet.Save(message.GameSession, state))
            {
                return await Reject(message, "Could not persist the settlement before paying it.");
            }

            return await CompletePayingAsync(message, state);
        }

        private async Task<MessageResult> CompletePayingAsync(SettleRoundRequest message, GameState state)
        {
            if (state.LastSettlement == null)
            {
                return await Reject(message, "Paying state missing settlement snapshot.");
            }

            var winRgs = state.PendingWinCents;

            _logger.Log(
                $"PayWin round={message.RoundId} winRgs={winRgs} mode={message.GameMode} winId={state.LastWinId}");

            var win = await _fireworks.PayWin(
                FireballConstants.WinningType.SPIN,
                state.OperatorBetId,
                winRgs,
                RaceSessions.PaymentContext(message, state),
                betId: state.FireworksBetId,
                roundId: state.FireworksRoundId,
                roundClosed: true,
                winId: state.LastWinId, transactionId: state.LastWinId);

            return win ?? MessageResult.ErrorResult("Payment outcome unknown.", message.ActionId);
        }

        private async Task<MessageResult> FinishSettlement(BaseMessage message, GameState state)
        {
            state.WalletPhase = Constants.WalletPhase.Settled;
            state.OperationStartedAt = null;
            state.PendingWinCents = 0;
            state.LastRoundBets = BetMath.CloneBets(state.LockedBets);
            state.CarryForwardBets = state.LockedBets
                .Where(b => state.LastSettlement.ById.TryGetValue(b.Id, out var o) && o.Won)
                .Select(BetMath.CloneBet)
                .ToList();
            await ReplayPersistence.SaveAsync(
                _fireworks,
                _wallet,
                message.GameSession,
                state,
                message.ReplayId);
            return await _fireworks.SendMessageToClient(
                new SettleResultResponse(
                    message,
                    state.LastSettlement,
                    state.WalletPhase,
                    state.Balance));
        }

        public async Task<MessageResult> OnWinConfirmed(IntegrationWinningPaid message)
        {
            var validation = await _fireworks.ValidateMessage(message);
            if (!validation.IsValid)
            {
                return validation.ErrorSentResult;
            }

            var state = await _wallet.Load(message.GameSession) ?? new GameState();
            var bindError = SessionGuard.ValidateRoundAndApply(state, message);
            if (bindError != null)
            {
                _logger.LogError(bindError);
                return MessageResult.ErrorResult(bindError, message.ActionId);
            }

            if (state.LastWinId == null || (message.WinId.HasValue && state.LastWinId != message.WinId)
                || string.IsNullOrEmpty(state.OperatorBetId) || state.OperatorBetId != message.OperatorBetId
                || state.FireworksBetId == null || (message.BetId.HasValue && state.FireworksBetId != message.BetId)
                || state.FireworksRoundId == null || (message.RoundId.HasValue && state.FireworksRoundId != message.RoundId)
                || state.SettleActionId != message.ActionId)
            {
                return MessageResult.ErrorResult("Payment confirmation does not match the pending operation.", message.ActionId);
            }

            if (state.WalletPhase is Constants.WalletPhase.Settled or Constants.WalletPhase.Refunded)
            {
                return MessageResult.SuccessResult("Payment already confirmed.", message.ActionId);
            }
            if (state.PendingWinCents != message.Amount)
            {
                return MessageResult.ErrorResult("Payment confirmation amount does not match.", message.ActionId);
            }

            if (SessionGuard.IsCurrentCurrency(state, message))
                state.Balance = message.Balance;
            if (state.WalletPhase == Constants.WalletPhase.Paying && state.LastSettlement != null)
                return await FinishSettlement(message, state);

            if (state.WalletPhase == Constants.WalletPhase.Refunding)
            {
                var refunded = BetMode.FromRgsAmount(message, state.PendingWinCents);
                state.WalletPhase = Constants.WalletPhase.Refunded;
                state.OperationStartedAt = null;
                state.PendingWinCents = 0;
                state.LastRoundBets = BetMath.CloneBets(state.LockedBets);
                state.PendingBets.Clear();
                state.LockedBets.Clear();
                await ReplayPersistence.SaveAsync(_fireworks, _wallet, message.GameSession, state, message.ReplayId);
                return await _fireworks.SendMessageToClient(new RefundResultResponse(message, state, refunded));
            }

            return MessageResult.ErrorResult("Unexpected payment phase.", message.ActionId);
        }

        public async Task<MessageResult> OnWinRejected(ErrorMessage message)
        {
            const string messageText = "Win pay was rejected.";
            return await _fireworks.SendErrorToClient(
                new ErrorMessage(
                    FireballConstants.MessagesNames.WINNING_PAY_REJECTED,
                    ErrorCode.InGame,
                    messageText,
                    message));
        }

        private async Task<MessageResult> Reject(BaseMessage message, string text)
        {
            _logger.LogError(text);
            return await _fireworks.SendErrorToClient(
                new ErrorMessage(
                    Constants.Messages.SettleResult,
                    ErrorCode.InGame,
                    text,
                    message));
        }
    }
}
