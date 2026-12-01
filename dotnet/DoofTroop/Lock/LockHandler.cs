using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DoofTroop.Wallet;
using DoofTroop.Auth;
using DoofTroop.Betting;
using DoofTroop.Cancel;
using DoofTroop.Messages;
using DoofTroop.Supabase;
using Fireball.Fireworks;
using Fireball.Fireworks.Core;
using Fireball.Fireworks.IntegrationModule;
using Fireball.Fireworks.Models;
using Microsoft.Extensions.Logging;

namespace DoofTroop.Lock
{
    public interface ILockHandler
    {
        Task<MessageResult> LockBets(LockBetsRequest message);
        Task<MessageResult> EnsureLockedAsync(BaseMessage message, string roundId);
        Task<MessageResult> OnBetPlaced(IntegrationBetPlaced message);
        Task<MessageResult> OnBetRejected(ErrorMessage message);
    }

    public class LockHandler : ILockHandler
    {
        private readonly IFireballLogger _logger;
        private readonly IFireworks _fireworks;
        private readonly IWalletStore _wallet;
        private readonly ISupabaseRoundsClient _rounds;
        private readonly ICancelHandler _cancel;

        public LockHandler(
            ILogger<LockHandler> logger,
            IFireworks fireworks,
            ISupabaseRoundsClient rounds,
            ICancelHandler cancel, IWalletStore wallet = null)
        {
            _logger = new FireballLogger(nameof(LockHandler), logger);
            _fireworks = fireworks;
            _wallet = wallet ?? new FireworksWalletStore(fireworks);
            _rounds = rounds;
            _cancel = cancel;
        }

        public async Task<MessageResult> LockBets(LockBetsRequest message)
        {
            return await EnsureLockedAsync(message, message.RoundId);
        }

        public async Task<MessageResult> EnsureLockedAsync(BaseMessage message, string roundId)
        {
            if (string.IsNullOrWhiteSpace(roundId))
            {
                return await Reject(message, "roundId is required.");
            }

            var state = await _wallet.Load(message.GameSession) ?? new GameState();
            var bindError = SessionGuard.ValidateRoundAndApply(state, message);
            if (bindError != null)
            {
                return await Reject(message, bindError);
            }

            if (state.CurrentRoundId == roundId
                && state.WalletPhase == Constants.WalletPhase.Locked
                && state.LockedBets?.Count > 0)
            {
                var lockedRound = await _rounds.GetRoundByIdAsync(roundId);
                if (lockedRound != null && lockedRound.IsCancelled())
                {
                    _logger.Log($"Lock on CANCELLED locked round={roundId}; routing to cancel.");
                    await _wallet.SaveRequired(message.GameSession, state);
                    return await _cancel.CancelRoundFrom(message, roundId);
                }

                return await _fireworks.SendMessageToClient(new BetsLockedResponse(message, state));
            }

            if (state.CurrentRoundId == roundId && state.WalletPhase == Constants.WalletPhase.Settled)
            {
                return MessageResult.SuccessResult("Already settled for round.", message.ActionId);
            }

            if (state.CurrentRoundId == roundId
                && state.WalletPhase is Constants.WalletPhase.Paying or Constants.WalletPhase.Refunding)
            {
                return await Reject(message, $"Cannot lock while {state.WalletPhase}.");
            }

            if (state.CurrentRoundId == roundId && state.WalletPhase == Constants.WalletPhase.Rejected)
            {
                return await Reject(message, "Bets were rejected for this round.");
            }

            if (state.CurrentRoundId == roundId && state.WalletPhase == Constants.WalletPhase.Locking)
            {
                if (state.LastActionId == message.ActionId)
                {
                    return MessageResult.SuccessResult("Lock already in progress.", message.ActionId);
                }

                return await Reject(message, "Lock already in progress for another action.");
            }

            // Block locking a new round while another round still holds wallet claim.
            if ((state.WalletPhase is Constants.WalletPhase.Locking
                    or Constants.WalletPhase.Locked
                    or Constants.WalletPhase.Paying
                    or Constants.WalletPhase.Refunding)
                && !string.IsNullOrEmpty(state.CurrentRoundId)
                && state.CurrentRoundId != roundId)
            {
                return await Reject(
                    message,
                    $"Cannot lock round {roundId}; wallet busy on {state.CurrentRoundId} ({state.WalletPhase}).");
            }

            var round = await _rounds.GetRoundByIdAsync(roundId);
            if (round == null)
            {
                return await Reject(message, "Round not found.");
            }

            var channelError = RoundAccess.ValidateChannel(round);
            if (channelError != null)
            {
                return await Reject(message, channelError);
            }

            var testError = RoundAccess.ValidateTestMoney(round, BetMode.IsCoins(message));
            if (testError != null)
            {
                return await Reject(message, testError);
            }

            if (round.IsCancelled())
            {
                _logger.Log($"Lock on CANCELLED round={roundId}; routing to cancel.");
                await _wallet.SaveRequired(message.GameSession, state);
                return await _cancel.CancelRoundFrom(message, roundId);
            }

            if (round.IsBettingOpen())
            {
                return await Reject(message, "Cannot lock while betting is still open.");
            }

            if (!round.IsBettingClosedOrLater())
            {
                return await Reject(message, $"Cannot lock in round status {round.Status}.");
            }

            if (state.CurrentRoundId != roundId)
            {
                return await Reject(message, "No pending bets for this round on the server.");
            }

            var pending = state.PendingBets ?? new List<PlayerBet>();
            if (pending.Count == 0)
            {
                state.WalletPhase = Constants.WalletPhase.Idle;
                await _wallet.SaveRequired(message.GameSession, state);
                return await Reject(message, "No pending bets to lock.");
            }

            var boardError = BetIntegrity.ValidatePendingBoard(state, message);
            if (boardError != null)
            {
                return await Reject(message, boardError);
            }

            var totalStake = BetMath.BetsStakeTotal(pending);
            var stakeRgs = BetMode.ToRgsAmount(message, totalStake);
            if (stakeRgs <= 0)
            {
                return await Reject(message, "Total stake must be positive.");
            }

            state.CurrentRoundId = roundId;
            state.RoundStatusSnapshot = round.Status;
            state.TestMoneyOnly = round.TestMoneyOnly;
            state.WalletPhase = Constants.WalletPhase.Locking;
            state.OperationStartedAt = DateTimeOffset.UtcNow;
            state.LastActionId = message.ActionId;
            state.LockedBets = BetMath.CloneBets(pending);
            state.LockedStakeCents = stakeRgs;
            state.LockedBetsHash = BetIntegrity.ComputeBetsHash(state.LockedBets);
            state.Currency = state.BoundCurrency ?? message.Currency ?? state.Currency;
            state.GameMode = state.BoundGameMode ?? message.GameMode ?? state.GameMode;
            state.FireworksBetId = Guid.NewGuid();
            state.FireworksRoundId = Guid.NewGuid();
            state.OperatorBetId = null;
            state.LastWinId = null;
            state.PendingWinCents = 0;
            state.SettleActionId = null;

            if (!await _wallet.Save(message.GameSession, state))
            {
                return await Reject(message, "Could not persist the stake before placing it.");
            }

            _logger.Log($"PlaceBet round={roundId} stakeRgs={stakeRgs} mode={message.GameMode}");
            return await _fireworks.PlaceBet(FireballConstants.BetType.SPIN, stakeRgs, RaceSessions.PaymentContext(message, state),
                betId: state.FireworksBetId, roundId: state.FireworksRoundId);
        }

        public async Task<MessageResult> OnBetPlaced(IntegrationBetPlaced message)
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
                return await Reject(message, bindError);
            }

            if (state.WalletPhase == Constants.WalletPhase.Locked
                && state.OperatorBetId == message.OperatorBetId)
            {
                return await _fireworks.SendMessageToClient(new BetsLockedResponse(message, state));
            }

            if (!MatchesPendingLock(state, message))
            {
                return MessageResult.ErrorResult("Bet confirmation does not match the pending stake.", message.ActionId);
            }

            if (message.Amount != state.LockedStakeCents)
            {
                _logger.LogError(
                    $"bet-placed amount mismatch msg={message.Amount} locked={state.LockedStakeCents}");
                return await Reject(message, "Bet amount does not match locked stake.");
            }

            if (_wallet is RoundWalletStore
                && (string.IsNullOrWhiteSpace(message.OperatorBetId)
                    || !message.BetId.HasValue || !message.RoundId.HasValue
                    || (state.FireworksBetId != null && state.FireworksBetId != message.BetId)
                    || (state.FireworksRoundId != null && state.FireworksRoundId != message.RoundId)))
                return MessageResult.ErrorResult("Bet confirmation identifiers do not match.", message.ActionId);

            state.WalletPhase = Constants.WalletPhase.Locked;
            state.OperationStartedAt = null;
            state.OperatorBetId = message.OperatorBetId;
            state.FireworksBetId = message.BetId ?? state.FireworksBetId;
            state.FireworksRoundId = message.RoundId ?? state.FireworksRoundId;
            if (!string.IsNullOrEmpty(message.ReplayId))
            {
                state.LastReplayId = message.ReplayId;
            }
            if (SessionGuard.IsCurrentCurrency(state, message))
                state.Balance = message.Balance;
            state.Currency = state.BoundCurrency ?? message.Currency ?? state.Currency;
            state.PendingBets = new List<PlayerBet>();
            state.UndoStack = new List<UndoSnapshot>();

            await _wallet.SaveRequired(message.GameSession, state);
            return await _fireworks.SendMessageToClient(new BetsLockedResponse(message, state));
        }

        public async Task<MessageResult> OnBetRejected(ErrorMessage message)
        {
            var validation = await _fireworks.ValidateMessage(message);
            if (!validation.IsValid)
            {
                return validation.ErrorSentResult;
            }

            var state = await _wallet.Load(message.GameSession);
            if (SessionGuard.ValidateRoundAndApply(state, message) is { } bindError)
            {
                return MessageResult.ErrorResult(bindError, message.ActionId);
            }

            if (!MatchesPendingLock(state, message))
            {
                return MessageResult.ErrorResult("Bet rejection does not match the pending stake.", message.ActionId);
            }

            state.WalletPhase = Constants.WalletPhase.Rejected;
            state.OperationStartedAt = null;
            state.PendingBets = new List<PlayerBet>();
            state.LockedBets = new List<PlayerBet>();
            state.LockedStakeCents = 0;
            state.OperatorBetId = null;
            state.FireworksBetId = null;
            state.FireworksRoundId = null;
            state.LockedBetsHash = null;
            state.UndoStack = new List<UndoSnapshot>();
            if (message.Balance.HasValue)
            {
                if (SessionGuard.IsCurrentCurrency(state, message))
                    state.Balance = message.Balance.Value;
            }

            await _wallet.SaveRequired(message.GameSession, state);
            return await _fireworks.SendErrorToClient(
                new ErrorMessage(
                    Constants.Messages.BetsRejected,
                    message.Code,
                    "Bet placement rejected.",
                    message));
        }

        private static bool MatchesPendingLock(GameState state, BaseMessage message) =>
            state.WalletPhase == Constants.WalletPhase.Locking
            && !string.IsNullOrWhiteSpace(state.LastActionId)
            && string.Equals(state.LastActionId, message.ActionId, StringComparison.Ordinal);

        private async Task<MessageResult> Reject(BaseMessage message, string text)
        {
            _logger.LogError(text);
            return await _fireworks.SendErrorToClient(
                new ErrorMessage(
                    Constants.Messages.BetsRejected,
                    ErrorCode.InGame,
                    text,
                    message));
        }
    }
}
