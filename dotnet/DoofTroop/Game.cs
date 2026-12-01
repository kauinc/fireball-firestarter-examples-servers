using System.Threading.Tasks;
using DoofTroop.Auth;
using DoofTroop.Betting;
using DoofTroop.Cancel;
using DoofTroop.Lock;
using DoofTroop.Messages;
using DoofTroop.Settlement;
using DoofTroop.Wallet;
using Fireball.Fireworks;
using Fireball.Fireworks.Core;
using Fireball.Fireworks.IntegrationModule;
using Fireball.Fireworks.Models;
using Microsoft.Extensions.Logging;

namespace DoofTroop
{
    public interface IGame
    {
        Task<MessageResult> SwitchMessage(ParseResult result);
    }

    public class Game : IGame
    {
        private readonly IFireballLogger _logger;
        private readonly IAuth _auth;
        private readonly IBettingHandler _betting;
        private readonly ILockHandler _lockHandler;
        private readonly ISettlementHandler _settlement;
        private readonly RaceSessions _raceSessions;
        private readonly IFireworks _fireworks;

        public Game(
            ILogger<Game> logger,
            IAuth auth,
            IBettingHandler betting,
            ILockHandler lockHandler,
            ISettlementHandler settlement,
            RaceSessions raceSessions, IFireworks fireworks)
        {
            _logger = new FireballLogger(nameof(Game), logger);
            _auth = auth;
            _betting = betting;
            _lockHandler = lockHandler;
            _settlement = settlement;
            _raceSessions = raceSessions;
            _fireworks = fireworks;
        }

        public async Task<MessageResult> SwitchMessage(ParseResult result)
        {
            if (!result.IsSuccess)
            {
                return MessageResult.ErrorResult("Error Parse message...");
            }

            if (IsPaymentCallback(result.MessageName))
            {
                var message = result.ToMessage<BaseMessage>();
                if (string.IsNullOrWhiteSpace(message?.GameSession))
                    return MessageResult.ErrorResult("Payment callback is missing its session.");
                var walletId = await _raceSessions.ResolveWallet(message.GameSession, message.PlayerId);
                if (walletId == null) return MessageResult.ErrorResult("Payment wallet not found.", message.ActionId);
                foreach (var field in result.MessageObject.Properties())
                {
                    if (string.Equals(field.Name, nameof(BaseMessage.GameSession), System.StringComparison.OrdinalIgnoreCase))
                        field.Value = walletId;
                }
            }

            switch (result.MessageName)
            {
                case FireballConstants.MessagesNames.AUTHENTICATE:
                    return await _auth.TryAuth(result.ToMessage<AuthMessage>());
                case FireballConstants.MessagesNames.SESSION:
                    return await _auth.OnAuthSuccess(result.ToMessage<SessionMessage<GameState>>());
                case FireballConstants.MessagesNames.AUTHENTICATE_REJECT:
                    return await _auth.OnAuthReject(result.ToMessage<ErrorMessage>());
                case FireballConstants.MessagesNames.DISCONNECTED:
                    return await _auth.OnDisconnected(result.ToMessage<BaseMessage>());

                case Constants.Messages.PlaceChip:
                    return await _betting.PlaceChip(result.ToMessage<PlaceChipRequest>());
                case Constants.Messages.RemoveChip:
                    return await _betting.RemoveChip(result.ToMessage<RemoveChipRequest>());
                case Constants.Messages.ClearBets:
                    return await _betting.ClearBets(result.ToMessage<ClearBetsRequest>());
                case Constants.Messages.DoubleBets:
                    return await _betting.DoubleBets(result.ToMessage<DoubleBetsRequest>());
                case Constants.Messages.RepeatLast:
                    return await _betting.RepeatLast(result.ToMessage<RepeatLastRequest>());
                case Constants.Messages.UndoBets:
                    return await _betting.UndoBets(result.ToMessage<UndoBetsRequest>());
                case Constants.Messages.SetComboPick:
                    return await _betting.SetComboPick(result.ToMessage<SetComboPickRequest>());
                case Constants.Messages.SetCrazyComboPicks:
                    return await _betting.SetCrazyComboPicks(result.ToMessage<SetCrazyComboPicksRequest>());
                case Constants.Messages.CarryForward:
                    return await _betting.CarryForward(result.ToMessage<CarryForwardRequest>());

                case Constants.Messages.LockBets:
                case Constants.Messages.SettleRound:
                case Constants.Messages.CancelRound:
                    var legacyRequest = result.ToMessage<BaseMessage>();
                    var error = new ErrorMessage(FireballConstants.MessagesNames.ERROR,
                        ErrorCode.InGame, "This game client is out of date. Please reopen the latest game version.", legacyRequest);
                    error.GameSession = null;
                    return await _fireworks.SendErrorToClient(error, ErrorCode.InGame);
                case FireballConstants.MessagesNames.BET_PLACED:
                    return await _lockHandler.OnBetPlaced(result.ToMessage<IntegrationBetPlaced>());
                case FireballConstants.MessagesNames.BET_PLACE_REJECTED:
                    return await _lockHandler.OnBetRejected(result.ToMessage<ErrorMessage>());

                case FireballConstants.MessagesNames.WINNING_PAID:
                    return await _settlement.OnWinConfirmed(result.ToMessage<IntegrationWinningPaid>());
                case FireballConstants.MessagesNames.WINNING_PAY_REJECTED:
                    return await _settlement.OnWinRejected(result.ToMessage<ErrorMessage>());


                default:
                    return MessageResult.ErrorResult($"Undefined message with name = {result.MessageName}");
            }
        }

        internal static bool AcceptsMessage(string name) => name is FireballConstants.MessagesNames.SESSION
                or FireballConstants.MessagesNames.AUTHENTICATE_REJECT
                or FireballConstants.MessagesNames.AUTHENTICATE
                or FireballConstants.MessagesNames.DISCONNECTED
                or Constants.Messages.PlaceChip or Constants.Messages.RemoveChip
                or Constants.Messages.ClearBets or Constants.Messages.DoubleBets
                or Constants.Messages.RepeatLast or Constants.Messages.UndoBets
                or Constants.Messages.SetComboPick or Constants.Messages.SetCrazyComboPicks
                or Constants.Messages.CarryForward
                or Constants.Messages.LockBets or Constants.Messages.SettleRound or Constants.Messages.CancelRound
            || IsPaymentCallback(name);

        internal static bool IsPaymentCallback(string name) => name is FireballConstants.MessagesNames.BET_PLACED
            or FireballConstants.MessagesNames.BET_PLACE_REJECTED
            or FireballConstants.MessagesNames.WINNING_PAID
            or FireballConstants.MessagesNames.WINNING_PAY_REJECTED;
    }
}
