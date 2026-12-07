using Fireball.Fireworks;
using Fireball.Fireworks.MultiplayerModule;
using System;
using System.Threading;
using System.Threading.Tasks;
using DoofTroop.Cancel;
using DoofTroop.Lock;
using DoofTroop.Messages;
using DoofTroop.Settlement;
using DoofTroop.Supabase;
using Fireball.Fireworks.Core;
using Fireball.Fireworks.Models;
using Microsoft.Extensions.Logging;

namespace DoofTroop.Wallet
{
    public sealed class RoundWalletWorker(
        IFireworks fireworks,
        ISupabaseRoundsClient rounds,
        ILockHandler locker,
        ISettlementHandler settlement,
        ICancelHandler cancel,
        ILogger<RoundWalletWorker> logger, IMultiplayer multiplayer = null, RoundRecovery recovery = null)
    {
        public const string CallbackName = "round-wallet-tick";

        public async Task Run(BaseMessage callback, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var session = await fireworks.GetGameSession(callback.GameSession)
                ?? throw new InvalidOperationException("Callback session unavailable.");
            if (session.GameId != callback.GameId || session.Environment != callback.Environment) return;
            if (!string.IsNullOrEmpty(session.ExternalSessionId))
            {
                if (session.Active) await RunRace(callback, session.ParseGameState<RaceSessionState>(), cancellationToken);
                return;
            }
            var wallet = session.ParseGameState<GameState>();
            if (wallet?.WalletContext == null) return;
            if (string.IsNullOrWhiteSpace(wallet.CurrentRoundId)
                || wallet.WalletPhase is Constants.WalletPhase.Idle or Constants.WalletPhase.Settled
                    or Constants.WalletPhase.Refunded or Constants.WalletPhase.Rejected) return;
            // Arm the next callback before doing work, so a failed transition is retried.
            await Arm(multiplayer, callback);
            if (wallet.WalletPhase is Constants.WalletPhase.Locking
                or Constants.WalletPhase.Paying or Constants.WalletPhase.Refunding)
            {
                if (wallet.OperationStartedAt < DateTimeOffset.UtcNow.AddMinutes(-5))
                    await Recover(wallet);
                return;
            }
            await Advance(await rounds.GetRoundByIdAsync(wallet.CurrentRoundId), wallet);
        }

        private async Task RunRace(BaseMessage callback, RaceSessionState race, CancellationToken cancellationToken)
        {
            if (race == null) throw new InvalidOperationException("Race state unavailable.");
            await Arm(multiplayer, callback);
            var round = await rounds.GetRoundByIdAsync(race.RoundId);
            if (round != null && (RoundAccess.ValidateChannel(round) != null || !round.IsBettingClosedOrLater())) return;
            if (!race.Frozen)
            {
                var lockId = Guid.NewGuid().ToString();
                race = await multiplayer.GetGameState<RaceSessionState>(callback.GameSession, lockId, DateTime.UtcNow.AddSeconds(30));
                if (race == null) return;
                race.Frozen = true;
                if (!await multiplayer.SaveGameState(callback.GameSession, race, lockId)) return;
            }

            var complete = true;
            foreach (var entry in race.Wallets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var personal = await fireworks.GetGameSession(entry.Value)
                        ?? throw new InvalidOperationException("Participant wallet unavailable.");
                    if (personal.LockTimeout > DateTime.UtcNow)
                    {
                        complete = false;
                        continue;
                    }
                    var wallet = personal.ParseGameState<GameState>();
                    if (wallet?.BoundPlayerId != entry.Key) throw new InvalidOperationException("Participant wallet mismatch.");
                    if (wallet.CurrentRoundId != race.RoundId || wallet.RaceSessionId != callback.GameSession) continue;
                    if (wallet.WalletPhase is Constants.WalletPhase.Idle or Constants.WalletPhase.Settled
                        or Constants.WalletPhase.Refunded or Constants.WalletPhase.Rejected) continue;
                    complete = false;
                    if (wallet.WalletPhase == Constants.WalletPhase.Pending && round != null && !round.IsCancelled()
                        && (wallet.PendingBets?.Count ?? 0) > 0)
                    {
                        var context = wallet.RoundContext ?? wallet.WalletContext
                            ?? throw new InvalidOperationException("Participant operator context unavailable.");
                        var added = await multiplayer.AddPlayerToGameSession(callback.GameSession,
                            new Fireball.Fireworks.SessionModule.Player
                            {
                                PlayerId = entry.Key,
                                OperatorId = context.OperatorId,
                                OperatorPlayerId = context.OperatorPlayerId,
                                OperatorSessionId = context.OperatorPlayerSession
                            });
                        if (!added) continue;
                    }
                    await Advance(round, wallet);
                    if (wallet.OperationStartedAt < DateTimeOffset.UtcNow.AddMinutes(-5))
                        logger.LogWarning("Wallet requires reconciliation for round {RoundId}.", race.RoundId);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    complete = false;
                    logger.LogWarning("Race participant could not be processed ({ErrorType}).", ex.GetType().Name);
                }
            }
            if (complete)
                await multiplayer.CloseGameSession(callback.GameSession);
        }

        public static async Task Arm(IMultiplayer multiplayer, BaseMessage context)
        {
            var callback = new BaseMessage
            {
                Name = CallbackName,
                ActionId = Guid.NewGuid().ToString(),
                GameSession = context.GameSession,
                GameId = context.GameId,
                Environment = context.Environment
            };
            // Cloud Tasks retains completed task names for deduplication. Each
            // successor needs a fresh name, including when scheduled by its predecessor.
            // An outstanding successor stops naturally when it reads a closed session.
            var callbackId = "wallet-" + context.GameSession + "-" + callback.ActionId;
            var result = await multiplayer.ScheduleCallback(callback, callbackId, 10d);
            if (result?.IsSuccess() != true)
                throw new InvalidOperationException("Could not schedule wallet callback.");
        }
        private Task<MessageResult> Recover(GameState wallet)
        {
            var context = wallet.RoundContext ?? wallet.WalletContext;
            if (recovery == null || context == null || wallet.FireworksRoundId == null)
                throw new InvalidOperationException("Wallet recovery is unavailable.");
            return recovery.Run(new MonitoringCloseRoundRequest
            {
                GameId = context.GameId, Environment = context.Environment,
                OperatorId = context.OperatorId, PlayerId = context.PlayerId,
                GameSessionId = wallet.RaceSessionId ?? context.GameSession,
                RoundId = wallet.FireworksRoundId.Value, BetId = wallet.FireworksBetId
            }, armCallback: false);
        }

        internal async Task<MessageResult> Advance(RoundRow round, GameState wallet)
        {
            if (wallet?.WalletContext == null) return null;
            // Pending payments have a durable snapshot and do not need Supabase
            // to be available again before retrying the original operation.
            if (wallet.WalletPhase is Constants.WalletPhase.Locking or Constants.WalletPhase.Paying or Constants.WalletPhase.Refunding)
            {
                if (wallet.OperationStartedAt < DateTimeOffset.UtcNow.AddMinutes(-5))
                    return await Recover(wallet);
                return null;
            }
            if (wallet.WalletPhase == Constants.WalletPhase.Locked
                && wallet.RecoveryRefundRoundId == wallet.CurrentRoundId)
                return await Recover(wallet);
            if (round == null || round.Id != wallet.CurrentRoundId
                || RoundAccess.ValidateChannel(round) != null
                || wallet.WalletPhase is not (Constants.WalletPhase.Pending or Constants.WalletPhase.Locked))
                return null;
            if (wallet.WalletPhase == Constants.WalletPhase.Locked && !round.IsCancelled() && !round.IsReadyToSettle()
                && (wallet.RoundOpenedAt ?? round.CreatedAt) is { } opened
                && DateTimeOffset.UtcNow - opened >= RoundRecovery.RefundAfter)
                return await Recover(wallet);

            var context = new BaseMessage();
            context.CopyBaseParams(wallet.RoundContext ?? wallet.WalletContext);
            context.ActionId = Guid.NewGuid().ToString();
            context.MessageTimestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            context.ReplayId = wallet.LastReplayId;
            if (round.IsCancelled() || wallet.RecoveryRefundRoundId == wallet.CurrentRoundId)
                return await cancel.CancelRoundFrom(context, round.Id);

            if (wallet.WalletPhase == Constants.WalletPhase.Pending
                && (wallet.PendingBets?.Count ?? 0) > 0 && round.IsBettingClosedOrLater())
            {
                context.Name = Constants.Messages.LockBets;
                return await locker.EnsureLockedAsync(context, round.Id);
            }

            if (wallet.WalletPhase == Constants.WalletPhase.Locked && round.IsReadyToSettle())
            {
                var request = new SettleRoundRequest();
                request.CopyBaseParams(context);
                request.Name = Constants.Messages.SettleRound;
                request.RoundId = round.Id;
                return await settlement.SettleRound(request);
            }
            return null;
        }
    }
}
