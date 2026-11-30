using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Fireball.Fireworks;
using Fireball.Fireworks.Models;
using Fireball.Fireworks.MultiplayerModule;

namespace DoofTroop.Wallet
{
    public sealed class RaceSessionState
    {
        public string RoundId { get; set; }
        public bool Frozen { get; set; }
        public Dictionary<string, string> Wallets { get; set; } = new();
    }

    public sealed class RaceSessions(IMultiplayer multiplayer, IFireworks fireworks)
    {
        public async Task Register(BaseMessage message, GameState wallet)
        {
            var roundId = wallet.CurrentRoundId;
            var existing = await multiplayer.GetOrCreateExternalSession(message, roundId,
                new RaceSessionState { RoundId = roundId });
            if (!existing.Active) throw new InvalidOperationException("Race session has ended.");
            var lockId = Guid.NewGuid().ToString();
            var state = await multiplayer.GetGameState<RaceSessionState>(existing.Id, lockId, DateTime.UtcNow.AddSeconds(30));
            if (state?.RoundId != roundId) throw new InvalidOperationException("Race session could not be locked.");
            if (state.Frozen) throw new InvalidOperationException("Race entries are closed.");

            if (state.Wallets.TryGetValue(message.PlayerId, out var registered)
                && registered != message.GameSession)
                throw new InvalidOperationException("Player already has a wallet in this race.");

            var callback = new BaseMessage();
            callback.CopyBaseParams(message);
            callback.GameSession = existing.Id;
            await RoundWalletWorker.Arm(multiplayer, callback);
            state.Wallets[message.PlayerId] = message.GameSession;
            if (!await multiplayer.SaveGameState(existing.Id, state, lockId))
                throw new InvalidOperationException("Race entry could not be saved.");
            wallet.RaceSessionId = existing.Id;
        }

        public async Task<string> ResolveWallet(string sessionId, string playerId)
        {
            var session = await fireworks.GetGameSession(sessionId);
            if (session == null) throw new InvalidOperationException("Payment session unavailable.");
            if (string.IsNullOrEmpty(session.ExternalSessionId)) return sessionId;
            var race = session.ParseGameState<RaceSessionState>();
            if (playerId == null || race?.Wallets.TryGetValue(playerId, out var walletId) != true)
                return null;
            var wallet = await fireworks.GetGameState<GameState>(walletId);
            return wallet?.RaceSessionId == sessionId && wallet.BoundPlayerId == playerId ? walletId : null;
        }

        internal static BaseMessage PaymentContext(BaseMessage source, GameState state)
        {
            if (string.IsNullOrEmpty(state.RaceSessionId)) return source;
            var context = new BaseMessage();
            context.CopyBaseParams(source);
            context.Name = source.Name;
            context.GameSession = state.RaceSessionId;
            return context;
        }
    }
}
