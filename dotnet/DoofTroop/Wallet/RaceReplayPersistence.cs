using System;
using System.Threading.Tasks;
using Fireball.Fireworks.MultiplayerModule;
using Newtonsoft.Json.Linq;

namespace DoofTroop.Wallet
{
    /// <summary>Payments belong to the race session, while balances belong to personal wallets.</summary>
    public static class RaceReplayPersistence
    {
        public static async Task Save(IMultiplayer multiplayer, string walletSession, GameState wallet, string replayId)
        {
            if (string.IsNullOrEmpty(wallet.RaceSessionId)) return;
            if (string.IsNullOrWhiteSpace(replayId)) throw new InvalidOperationException("Race replay ID is missing.");
            var lockId = Guid.NewGuid().ToString();
            var race = await multiplayer.GetGameState<RaceSessionState>(wallet.RaceSessionId, lockId, DateTime.UtcNow.AddSeconds(30));
            if (race == null) throw new WalletBusyException();
            var saved = false;
            try
            {
                if (race.RoundId != wallet.CurrentRoundId || wallet.BoundPlayerId == null
                    || !race.Wallets.TryGetValue(wallet.BoundPlayerId, out var owner) || owner != walletSession)
                    throw new InvalidOperationException("Replay wallet does not belong to this race.");

                // Preserve the locked participant map. Only copy display data: never put wallet
                // tokens, signed contexts or another player's balance into the shared replay.
                var snapshot = JObject.FromObject(race);
                var board = JObject.FromObject(new
                {
                    wallet.CurrentRoundId, wallet.WalletPhase, wallet.LockedBets, wallet.LastRoundBets,
                    wallet.ComboPick, wallet.CrazyComboPicks, wallet.LastSettlement,
                    wallet.LockedStakeCents, Currency = wallet.RoundContext?.Currency ?? wallet.Currency,
                    GameMode = wallet.RoundContext?.GameMode ?? wallet.GameMode
                });
                foreach (var field in board.Properties()) snapshot[field.Name] = field.Value.DeepClone();
                saved = await multiplayer.SaveGameStateForReplay(wallet.RaceSessionId, snapshot, replayId, lockId);
                if (!saved) throw new InvalidOperationException("Race replay snapshot could not be saved.");
            }
            finally
            {
                if (!saved)
                    await multiplayer.GetGameState<RaceSessionState>(wallet.RaceSessionId, lockId, DateTime.UtcNow);
            }
        }
    }
}
