using System;
using System.Runtime.CompilerServices;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Fireball.Fireworks;
using Fireball.Fireworks.MultiplayerModule;

namespace DoofTroop.Wallet
{
    public interface IWalletStore
    {
        Task<GameState> Load(string sessionId);
        Task<bool> Save(string sessionId, GameState state);
    }

    internal static class WalletStoreExtensions
    {
        public static async Task SaveRequired(this IWalletStore wallet, string sessionId, GameState state)
        {
            if (!await wallet.Save(sessionId, state))
                throw new InvalidOperationException("Wallet state could not be saved.");
        }
    }

    internal sealed class FireworksWalletStore(IFireworks fireworks) : IWalletStore
    {
        public Task<GameState> Load(string sessionId) => fireworks.GetGameState<GameState>(sessionId);
        public Task<bool> Save(string sessionId, GameState state) => fireworks.SaveGameState(sessionId, state);
    }

    public sealed class WalletBusyException() : InvalidOperationException(
        "Wallet is busy processing another operation. Please try again.");

    public sealed class RoundWalletStore(IMultiplayer multiplayer, IFireworks fireworks = null) : IWalletStore
    {
        private sealed record Claim(string Session, string LockId);
        private readonly ConditionalWeakTable<GameState, Claim> _claims = new();
        private readonly AsyncLocal<Operation> _operation = new();

        public IAsyncDisposable BeginOperation()
        {
            var operation = new Operation(this, _operation.Value);
            _operation.Value = operation;
            return operation;
        }

        private sealed class Operation(RoundWalletStore store, Operation previous) : IAsyncDisposable
        {
            internal readonly List<GameState> States = new();

            public async ValueTask DisposeAsync()
            {
                try
                {
                    foreach (var state in States) await store.Release(state);
                }
                finally
                {
                    store._operation.Value = previous;
                }
            }
        }

        public async Task<GameState> Load(string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId)) return null;
            var lockId = Guid.NewGuid().ToString();
            var state = await multiplayer.GetGameState<GameState>(sessionId, lockId, DateTime.UtcNow.AddSeconds(30));
            if (state == null)
            {
                var session = fireworks == null ? null : await fireworks.GetGameSession(sessionId);
                if (session?.LockTimeout > DateTime.UtcNow && session.ParseGameState<GameState>() != null)
                    throw new WalletBusyException();
                throw new InvalidOperationException("Session unavailable or locked.");
            }
            _claims.Add(state, new Claim(sessionId, lockId));
            _operation.Value?.States.Add(state);
            return state;
        }

        public async Task<bool> Save(string sessionId, GameState state)
        {
            if (!_claims.TryGetValue(state, out var claim) || claim.Session != sessionId)
                return false;
            var saved = await multiplayer.SaveGameState(sessionId, state, claim.LockId);
            if (saved) _claims.Remove(state);
            return saved;
        }

        public async Task Release(GameState state)
        {
            if (state == null || !_claims.TryGetValue(state, out var claim)) return;
            // Refresh this claim with an expired deadline. The Sessions lock condition
            // prevents taking an active lock belonging to another operation.
            // This changes lock metadata only and never writes wallet state.
            await multiplayer.GetGameState<GameState>(claim.Session, claim.LockId, DateTime.UtcNow);
            _claims.Remove(state);
        }

        public async Task<bool> SaveReplay(string sessionId, GameState state, string replayId)
        {
            if (!_claims.TryGetValue(state, out var claim) || claim.Session != sessionId)
                return false;
            await RaceReplayPersistence.Save(multiplayer, sessionId, state, replayId);
            var saved = await multiplayer.SaveGameStateForReplay(sessionId, state, replayId, claim.LockId);
            if (saved) _claims.Remove(state);
            return saved;
        }
    }
}
