using System.Threading.Tasks;
using DoofTroop.Wallet;
using Fireball.Fireworks.MultiplayerModule;
using Fireball.Fireworks;
using Fireball.Fireworks.Core;
using Fireball.Fireworks.Models;
using Microsoft.Extensions.Logging;

namespace DoofTroop.Auth
{
    public interface IAuth
    {
        Task<MessageResult> TryAuth(AuthMessage message);
        Task<MessageResult> OnAuthSuccess(SessionMessage<GameState> message);
        Task<MessageResult> OnAuthReject(ErrorMessage error);
        Task<MessageResult> OnDisconnected(BaseMessage message);
    }

    public class Auth : IAuth
    {
        private readonly IFireballLogger _logger;
        private readonly IFireworks _fireworks;
        private readonly IWalletStore _wallet;
        private readonly IMultiplayer _multiplayer;

        public Auth(ILogger<Auth> logger, IFireworks fireworks, IWalletStore wallet = null, IMultiplayer multiplayer = null)
        {
            _logger = new FireballLogger(nameof(Auth), logger);
            _fireworks = fireworks;
            _wallet = wallet ?? new FireworksWalletStore(fireworks);
            _multiplayer = multiplayer;
        }

        public async Task<MessageResult> TryAuth(AuthMessage message)
        {
            return await _fireworks.Authenticate(message);
        }

        public async Task<MessageResult> OnAuthSuccess(SessionMessage<GameState> message)
        {
            GameState claimedState = null;
            try
            {
                return await CompleteAuth(message, state => claimedState = state);
            }
            catch (WalletBusyException error)
            {
                return await Reject(message, error.Message);
            }
            catch (System.Exception)
            {
                await Reject(message, "Authentication could not complete. Please retry your launch.");
                throw;
            }
            finally
            {
                if (_wallet is RoundWalletStore lockedWallet)
                    await lockedWallet.Release(claimedState);
            }
        }

        private Task<MessageResult> Reject(BaseMessage message, string reason)
        {
            var rejection = new ErrorMessage(
                FireballConstants.MessagesNames.AUTHENTICATE_REJECT,
                ErrorCode.Authentication, reason, message);
            rejection.Name = FireballConstants.MessagesNames.AUTHENTICATE_REJECT;
            // Authentication has not joined the session group yet. The SDK uses
            // ConnectionId as its receiver when GameSession is absent.
            rejection.GameSession = null;
            return _fireworks.SendErrorToClient(rejection, ErrorCode.Authentication);
        }

        private async Task<MessageResult> CompleteAuth(SessionMessage<GameState> message, System.Action<GameState> claim)
        {
            if (string.IsNullOrWhiteSpace(message.GameId) || string.IsNullOrWhiteSpace(message.Environment)
                || string.IsNullOrWhiteSpace(message.GameMode) || string.IsNullOrWhiteSpace(message.Currency)
                || string.IsNullOrWhiteSpace(message.OperatorId) || string.IsNullOrWhiteSpace(message.OperatorPlayerId)
                || string.IsNullOrWhiteSpace(message.OperatorPlayerSession))
                return await Reject(message, "Incomplete verified session.");

            if (message.GameSession != null && _wallet is RoundWalletStore)
            {
                var selected = await _fireworks.GetGameSession(message.GameSession)
                    ?? throw new System.InvalidOperationException("Selected session unavailable.");
                if (!string.IsNullOrEmpty(selected.ExternalSessionId))
                {
                    var race = selected.ParseGameState<RaceSessionState>();
                    if (message.PlayerId == null || race?.Wallets.TryGetValue(message.PlayerId, out var walletId) != true)
                        return await Reject(message, "Personal wallet not found.");
                    message.GameSession = walletId;
                }
                else
                {
                    var existing = selected.ParseGameState<GameState>();
                    if (SessionGuard.HasBind(existing) && SessionGuard.ValidateAuthentication(existing, message) is { } mismatch)
                        return await Reject(message, mismatch);
                }
            }

            GameState state;
            if (message.GameSession != null)
            {
                state = await _wallet.Load(message.GameSession) ?? new GameState();
                claim(state);
                if (SessionGuard.HasBind(state) && SessionGuard.ValidateAuthentication(state, message) is { } error)
                    return await Reject(message, error);
            }
            else
            {
                state = new GameState { Balance = message.Balance };
                SessionGuard.ApplyBindFromSession(state, message);
                var gameSession = await _fireworks.CreatePermanentGameSession(state, message);
                if (gameSession == null) return await Reject(message, "Could not create a session.");
                message.UpdateGameSession(gameSession);
                state = await _wallet.Load(message.GameSession);
                claim(state);
            }

            var validation = await _fireworks.ValidateMessage(message);
            if (!validation.IsValid) return validation.ErrorSentResult;

            if (state.RoundContext == null && state.CurrentRoundId != null
                && state.WalletContext != null)
                state.RoundContext = state.WalletContext;
            var currencyChanged = !SessionGuard.IsCurrentCurrency(state, message);
            if (currencyChanged && state.WalletPhase is Constants.WalletPhase.Idle or Constants.WalletPhase.Settled
                or Constants.WalletPhase.Refunded or Constants.WalletPhase.Rejected)
            {
                state.LastRoundBets.Clear();
                state.CarryForwardBets.Clear();
            }
            SessionGuard.ApplyBindFromSession(state, message);
            state.Balance = message.Balance;
            state.MaxRoundStake = null;
            if (message.Extra?.TryGetValue("qtechMaxBetAmount", out var maximumText) == true)
            {
                if (!decimal.TryParse(maximumText, System.Globalization.NumberStyles.AllowDecimalPoint,
                    System.Globalization.CultureInfo.InvariantCulture, out var maximum) || maximum < 0)
                    return await Reject(message, "Invalid verified maximum bet.");
                state.MaxRoundStake = maximum;
            }
            state.WalletContext = new BaseMessage();
            state.WalletContext.CopyBaseParams(message);
            state.WalletContext.client_side = null;
            await _wallet.SaveRequired(message.GameSession, state);
            if (_multiplayer != null && state.CurrentRoundId != null
                && state.WalletPhase is not (Constants.WalletPhase.Idle or Constants.WalletPhase.Settled
                    or Constants.WalletPhase.Refunded or Constants.WalletPhase.Rejected))
            {
                var callback = new BaseMessage();
                callback.CopyBaseParams(state.WalletContext);
                callback.GameSession = state.RaceSessionId ?? message.GameSession;
                await RoundWalletWorker.Arm(_multiplayer, callback);
            }
            var sameRoundCurrency = state.RoundContext == null || string.Equals(
                state.RoundContext.Currency, message.Currency, System.StringComparison.OrdinalIgnoreCase);
            message.GameState = new GameState
            {
                CurrentRoundId = state.CurrentRoundId,
                WalletPhase = state.WalletPhase,
                PendingBets = sameRoundCurrency ? state.PendingBets : new(),
                LockedBets = sameRoundCurrency ? state.LockedBets : new(),
                LastRoundBets = sameRoundCurrency ? state.LastRoundBets : new(),
                CarryForwardBets = sameRoundCurrency ? state.CarryForwardBets : new(),
                ComboPick = sameRoundCurrency ? state.ComboPick : null,
                CrazyComboPicks = sameRoundCurrency ? state.CrazyComboPicks : new(),
                UndoStack = sameRoundCurrency ? state.UndoStack : new(),
                LastSettlement = sameRoundCurrency ? state.LastSettlement : null,
                Balance = state.Balance,
                MaxRoundStake = state.MaxRoundStake
            };
            return await _fireworks.SendSessionToClient(message);
        }

        public async Task<MessageResult> OnAuthReject(ErrorMessage error)
        {
            _logger.LogError("Authentication rejected.");
            error.GameSession = null;
            error.Reason = OperatorErrorText.ForAuthReject(error.Reason);
            return await _fireworks.SendErrorToClient(error, ErrorCode.Authentication);
        }

        public async Task<MessageResult> OnDisconnected(BaseMessage message)
        {
            return MessageResult.SuccessResult("successfully disconnected", message.ActionId);
        }
    }
}
