using System.Threading.Tasks;
using Fireball.Fireworks;
using DoofTroop.Wallet;

namespace DoofTroop
{
    /// <summary>
    /// Persist live session state, and when a ReplayId is known also write the
    /// snapshot into RGS replay storage (Aphrodite / Bonbonella pattern).
    /// </summary>
    public static class ReplayPersistence
    {
        public static async Task SaveAsync(
            IFireworks fireworks,
            IWalletStore wallet,
            string gameSession,
            GameState state,
            string replayIdHint = null)
        {
            if (!string.IsNullOrEmpty(replayIdHint))
            {
                state.LastReplayId = replayIdHint;
            }

            var replayId = state.LastReplayId;
            if (wallet is RoundWalletStore sessions && !string.IsNullOrEmpty(replayId))
            {
                if (!await sessions.SaveReplay(gameSession, state, replayId))
                    throw new System.InvalidOperationException("Could not save confirmed wallet and replay.");
                return;
            }
            await wallet.SaveRequired(gameSession, state);
            if (string.IsNullOrEmpty(replayId))
            {
                return;
            }

            await fireworks.SaveGameStateForReplay(gameSession, state, replayId);
        }
    }
}
