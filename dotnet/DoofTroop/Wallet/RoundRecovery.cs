using System;
using System.Threading;
using System.Threading.Tasks;
using DoofTroop.Cancel;
using DoofTroop.Messages;
using DoofTroop.Settlement;
using DoofTroop.Supabase;
using Fireball.Fireworks;
using Fireball.Fireworks.Core;
using Fireball.Fireworks.Models;
using Fireball.Fireworks.MultiplayerModule;

namespace DoofTroop.Wallet;

// RoundId/BetId identify the Fireball ledger, not the Supabase race.
public sealed class MonitoringCloseRoundRequest
{
    public string GameId { get; set; }
    public string Environment { get; set; }
    public string OperatorId { get; set; }
    public string PlayerId { get; set; }
    public string GameSessionId { get; set; }
    public Guid RoundId { get; set; }
    public Guid? BetId { get; set; }
}

public sealed class RoundRecovery(
    IFireworks fireworks, IWalletStore wallet, RaceSessions sessions,
    ISupabaseRoundsClient rounds, ISettlementHandler settlement, ICancelHandler cancel,
    IMultiplayer multiplayer = null, TimeProvider clock = null)
{
    public const string MessageName = "monitoring-close-round";
    internal static readonly TimeSpan RefundAfter = TimeSpan.FromHours(72);

    public async Task<MessageResult> Run(MonitoringCloseRoundRequest request,
        CancellationToken cancellationToken = default, bool armCallback = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request == null || request.RoundId == Guid.Empty
            || !Guid.TryParse(request.GameId, out _) || !Guid.TryParse(request.PlayerId, out _)
            || !Guid.TryParse(request.OperatorId, out _) || !Guid.TryParse(request.GameSessionId, out _)
            || request.Environment is not ("development" or "staging" or "production"))
            return MessageResult.ErrorResult("Invalid recovery identifiers.");

        var session = await fireworks.GetGameSession(request.GameSessionId);
        if (session?.GameId != request.GameId || session.Environment != request.Environment)
            return MessageResult.ErrorResult("Recovery session does not match game/environment.");
        var walletId = await sessions.ResolveWallet(request.GameSessionId, request.PlayerId);
        if (walletId == null) return MessageResult.ErrorResult("Recovery wallet not found.");
        var state = await wallet.Load(walletId);
        var stored = state?.RoundContext ?? state?.WalletContext;
        if (stored == null || state.BoundPlayerId != request.PlayerId
            || state.BoundGameId != request.GameId || state.BoundEnvironment != request.Environment
            || stored.PlayerId != request.PlayerId || stored.GameId != request.GameId
            || stored.Environment != request.Environment || stored.OperatorId != request.OperatorId
            || state.FireworksRoundId != request.RoundId
            || state.FireworksBetId == null || (request.BetId.HasValue && state.FireworksBetId != request.BetId)
            || string.IsNullOrWhiteSpace(state.CurrentRoundId))
            return MessageResult.ErrorResult("Recovery does not match the persisted stake.");

        if (state.WalletPhase is Constants.WalletPhase.Settled or Constants.WalletPhase.Refunded)
            return MessageResult.SuccessResult("Wallet already completed.");
        if (state.WalletPhase is not (Constants.WalletPhase.Locking or Constants.WalletPhase.Locked
            or Constants.WalletPhase.Paying or Constants.WalletPhase.Refunding))
            return MessageResult.ErrorResult("No durable stake to recover.");

        // Never use incoming tokens, amounts, OpenedAt, or recovery reason for money decisions.
        var context = new BaseMessage();
        context.CopyBaseParams(stored);
        context.GameSession = walletId;
        context.ConnectionId = null;
        context.ReplayId = state.LastReplayId;
        context.MessageTimestamp = (clock ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds();

        if (armCallback && multiplayer != null)
        {
            var callback = new BaseMessage();
            callback.CopyBaseParams(context);
            callback.GameSession = walletId;
            await RoundWalletWorker.Arm(multiplayer, callback);
        }

        if (state.WalletPhase == Constants.WalletPhase.Locking)
        {
            if (state.LockedStakeCents <= 0 || string.IsNullOrWhiteSpace(state.LastActionId))
                return MessageResult.ErrorResult("Pending stake snapshot is incomplete.");
            context.ActionId = state.LastActionId;
            var response = await fireworks.PlaceBet(FireballConstants.BetType.SPIN,
                state.LockedStakeCents, RaceSessions.PaymentContext(context, state),
                betId: state.FireworksBetId, roundId: state.FireworksRoundId, transactionId: state.FireworksBetId);
            return RequireSubmitted(response);
        }

        if (state.WalletPhase is Constants.WalletPhase.Paying or Constants.WalletPhase.Refunding)
        {
            if (state.LastWinId == null || string.IsNullOrWhiteSpace(state.SettleActionId)
                || string.IsNullOrWhiteSpace(state.OperatorBetId) || state.PendingWinCents < 0
                || (state.WalletPhase == Constants.WalletPhase.Paying && state.LastSettlement == null)
                || (state.WalletPhase == Constants.WalletPhase.Refunding && state.PendingWinCents <= 0))
                return MessageResult.ErrorResult("Pending payment snapshot is incomplete.");
            context.ActionId = state.SettleActionId;
            var paymentContext = state.WalletPhase == Constants.WalletPhase.Refunding
                ? CancelHandler.RefundPaymentContext(context, state)
                : RaceSessions.PaymentContext(context, state);
            var response = await fireworks.PayWin(FireballConstants.WinningType.SPIN,
                state.OperatorBetId, state.PendingWinCents, paymentContext,
                betId: state.FireworksBetId, roundId: state.FireworksRoundId,
                roundClosed: true, winId: state.LastWinId, transactionId: state.LastWinId);
            return RequireSubmitted(response);
        }

        var refund = state.RecoveryRefundRoundId == state.CurrentRoundId;
        RoundRow round = null;
        if (!refund)
        {
            round = await rounds.GetRoundByIdAsync(state.CurrentRoundId);
            // Missing data may be an outage, so do not turn it into a refund or a loss.
            if (round == null || round.Id != state.CurrentRoundId || RoundAccess.ValidateChannel(round) != null)
                throw new InvalidOperationException("Authoritative race data unavailable for recovery.");
            refund = round.IsCancelled();
        }
        if (!refund && !round.IsReadyToSettle())
        {
            if (round.Status is Constants.RoundStatus.ResultsRecorded or Constants.RoundStatus.Finished)
                throw new InvalidOperationException("Recorded race result is incomplete; reconciliation required.");
            var opened = state.RoundOpenedAt ?? round.CreatedAt;
            if (opened == null || (clock ?? TimeProvider.System).GetUtcNow() - opened.Value < RefundAfter)
                return MessageResult.SuccessResult("Waiting for an official result or the 72-hour refund deadline.");
            // Persist an irreversible refund decision before releasing the wallet claim.
            // Later race results must not turn this operation into a payout.
            state.RecoveryRefundRoundId = state.CurrentRoundId;
            refund = true;
        }
        context.ActionId = Guid.NewGuid().ToString();
        await wallet.SaveRequired(walletId, state);
        if (refund)
            return RequireSubmitted(await cancel.CancelRoundFrom(context, state.CurrentRoundId));
        var settle = new SettleRoundRequest();
        settle.CopyBaseParams(context);
        settle.RoundId = state.CurrentRoundId;
        return RequireSubmitted(await settlement.SettleRound(settle));
    }

    private static MessageResult RequireSubmitted(MessageResult result)
    {
        if (result?.IsSuccess() != true)
            throw new InvalidOperationException("Recovery operation was not accepted; retry required.");
        return result;
    }
}
