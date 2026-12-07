using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using DoofTroop.Wallet;
using DoofTroop.Auth;
using DoofTroop.Betting;
using DoofTroop.Messages;
using DoofTroop.Supabase;
using Fireball.Fireworks;
using Fireball.Fireworks.Core;
using Fireball.Fireworks.Models;
using Microsoft.Extensions.Logging;

namespace DoofTroop.Cancel
{
    public interface ICancelHandler
    {
        Task<MessageResult> CancelRound(CancelRoundRequest message);
        /// <summary>
        /// Build a cancel request from another game message (settle/lock dual-trigger).
        /// </summary>
        Task<MessageResult> CancelRoundFrom(BaseMessage source, string roundId);
    }

    public class CancelHandler : ICancelHandler
    {
        private readonly IFireballLogger _logger;
        private readonly IFireworks _fireworks;
        private readonly IWalletStore _wallet;
        private readonly ISupabaseRoundsClient _rounds;

        public CancelHandler(
            ILogger<CancelHandler> logger,
            IFireworks fireworks,
            ISupabaseRoundsClient rounds, IWalletStore wallet = null)
        {
            _logger = new FireballLogger(nameof(CancelHandler), logger);
            _fireworks = fireworks;
            _wallet = wallet ?? new FireworksWalletStore(fireworks);
            _rounds = rounds;
        }

        public Task<MessageResult> CancelRoundFrom(BaseMessage source, string roundId)
        {
            var request = new CancelRoundRequest();
            request.CopyBaseParams(source);
            request.Name = Constants.Messages.CancelRound;
            request.RoundId = roundId;
            return CancelRound(request);
        }

        public async Task<MessageResult> CancelRound(CancelRoundRequest message)
        {
            if (string.IsNullOrWhiteSpace(message.RoundId))
            {
                return await Reject(message, "roundId is required.");
            }

            var state = await _wallet.Load(message.GameSession) ?? new GameState();
            var recoveryRefund = state.RecoveryRefundRoundId == message.RoundId;
            var round = recoveryRefund ? null : await _rounds.GetRoundByIdAsync(message.RoundId);
            if (round == null && !recoveryRefund)
            {
                return await Reject(message, "Round not found.");
            }

            var channelError = round == null ? null : RoundAccess.ValidateChannel(round);
            if (channelError != null)
            {
                return await Reject(message, channelError);
            }

            if (!recoveryRefund && !round.IsCancelled())
            {
                return await Reject(message, "Supabase round is not CANCELLED.");
            }

            var bindError = SessionGuard.ValidateRoundAndApply(state, message);
            if (bindError != null)
            {
                return await Reject(message, bindError);
            }

            if (state.CurrentRoundId != message.RoundId)
                return await Reject(message, "Cancelled round does not own this wallet.");

            if (state.CurrentRoundId == message.RoundId
                && state.WalletPhase == Constants.WalletPhase.Refunded)
            {
                return await _fireworks.SendMessageToClient(
                    new RefundResultResponse(
                        message,
                        state,
                        BetMode.FromRgsAmount(message, state.LockedStakeCents)));
            }

            if (state.CurrentRoundId == message.RoundId
                && state.WalletPhase == Constants.WalletPhase.Refunding)
            {
                return MessageResult.SuccessResult("Awaiting refund confirmation.", message.ActionId);
            }

            if (state.CurrentRoundId == message.RoundId
                && state.WalletPhase == Constants.WalletPhase.Settled)
            {
                return await Reject(message, "Round already settled; cannot refund.");
            }

            if (state.CurrentRoundId == message.RoundId
                && state.WalletPhase == Constants.WalletPhase.Paying)
            {
                return await Reject(message, "Settlement in progress; cannot refund.");
            }

            // Dual-trigger: if pending bets exist and betting closed via cancel path before lock.
            if (state.CurrentRoundId == message.RoundId
                && state.WalletPhase is Constants.WalletPhase.Pending
                && (state.PendingBets?.Count ?? 0) > 0)
            {
                // Never PlaceBet on a cancelled round вЂ” drop pending instead.
                state.PendingBets = new List<PlayerBet>();
                state.UndoStack = new List<UndoSnapshot>();
                state.WalletPhase = Constants.WalletPhase.Idle;
                state.LockedStakeCents = 0;
                await _wallet.SaveRequired(message.GameSession, state);
                return await _fireworks.SendMessageToClient(
                    new RefundResultResponse(message, state, 0m));
            }

            if (state.WalletPhase is Constants.WalletPhase.Idle or Constants.WalletPhase.Rejected)
            {
                state.PendingBets = new List<PlayerBet>();
                state.LockedBets = new List<PlayerBet>();
                state.WalletPhase = Constants.WalletPhase.Idle;
                await _wallet.SaveRequired(message.GameSession, state);
                return await _fireworks.SendMessageToClient(
                    new RefundResultResponse(message, state, 0m));
            }

            if (state.WalletPhase == Constants.WalletPhase.Locking)
            {
                return await Reject(message, "Lock in progress; retry cancel after bets-locked or bets-rejected.");
            }

            if (state.WalletPhase != Constants.WalletPhase.Locked
                || string.IsNullOrWhiteSpace(state.OperatorBetId)
                || state.FireworksBetId == null || state.FireworksRoundId == null
                || state.LockedStakeCents <= 0)
            {
                return await Reject(message, "Original stake identifiers or amount are unavailable.");
            }

            // Claim Refunding BEFORE PayWin.
            state.SettleActionId = message.ActionId;
            state.PendingWinCents = state.LockedStakeCents;
            state.LastWinId = Guid.NewGuid();
            state.WalletPhase = Constants.WalletPhase.Refunding;
            state.OperationStartedAt = DateTimeOffset.UtcNow;
            state.LastActionId = message.ActionId;
            state.RoundStatusSnapshot = recoveryRefund ? "RECOVERY_REFUND" : round.Status;
            if (!await _wallet.Save(message.GameSession, state))
            {
                return await Reject(message, "Could not persist the refund before paying it.");
            }

            return await SubmitRefundAsync(message, state);
        }

        private async Task<MessageResult> SubmitRefundAsync(CancelRoundRequest message, GameState state)
        {
            var refundCents = state.PendingWinCents > 0 ? state.PendingWinCents : state.LockedStakeCents;

            _logger.Log($"Submitting refund for round {message.RoundId}.");

            // Keep Fireball's winning-paid callback for the game state machine, but ask
            // the QTech adapter to roll back the original withdrawal rather than record a win.
            var paymentContext = RefundPaymentContext(message, state);
            var win = await _fireworks.PayWin(
                FireballConstants.WinningType.SPIN,
                state.OperatorBetId,
                refundCents,
                paymentContext,
                betId: state.FireworksBetId,
                roundId: state.FireworksRoundId,
                roundClosed: true,
                winId: state.LastWinId, transactionId: state.LastWinId);

            return win ?? MessageResult.ErrorResult("Refund outcome unknown.", message.ActionId);
        }

        internal static BaseMessage RefundPaymentContext(BaseMessage message, GameState state)
        {
            var paymentContext = RaceSessions.PaymentContext(message, state);
            var verifiedContext = state.RoundContext ?? state.WalletContext;
            if (verifiedContext?.Extra?.TryGetValue("qtechProvider", out var provider) == true && provider == "true")
            {
                var rollbackContext = new BaseMessage();
                rollbackContext.CopyBaseParams(paymentContext);
                rollbackContext.Extra = new Dictionary<string, string>(verifiedContext.Extra)
                {
                    ["qtechRollback"] = "true"
                };
                paymentContext = rollbackContext;
            }
            return paymentContext;
        }

        private async Task<MessageResult> Reject(BaseMessage message, string text)
        {
            _logger.LogError(text);
            return await _fireworks.SendErrorToClient(
                new ErrorMessage(
                    Constants.Messages.RefundResult,
                    ErrorCode.InGame,
                    text,
                    message));
        }
    }
}
