using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Fireball.Fireworks;
using Fireball.Fireworks.Core;
using Fireball.Fireworks.Models;
using Fireball.Fireworks.SessionModule;
using Microsoft.Extensions.Logging;

namespace BlackJackMultiplayer
{
    public interface IAuth
    {
        Task<MessageResult> TryAuth(AuthMessage message);
        Task<MessageResult> OnAuthSuccess(SessionMessage message);
        Task<MessageResult> OnAuthReject(ErrorMessage error);
        Task<MessageResult> OnDisconnected(BaseMessage message);
    }
    
    public class Auth : IAuth
    {
        private readonly IFireballLogger _logger;
        private readonly IFireworks _fireworks;

        public Auth(ILogger<Game> logger, IFireworks fireworks)
        {
            _logger = new FireballLogger(nameof(Auth), logger);
            _fireworks = fireworks;
        }

        public async Task<MessageResult> TryAuth(AuthMessage message)
        {
            _logger.Log($"authenticate: {message.ToJson()}");

            // send the authenticating message
            return await _fireworks.Authenticate(message);
        }

        public async Task<MessageResult> OnAuthSuccess(SessionMessage message)
        {
            _logger.Log($"session: {message.ToJson()}");
            var gameSessionsList = await _fireworks.GetAllGameSessions(message);
            var activeMainSession = FindActiveMainSession(gameSessionsList);
            if (activeMainSession == null)
            {
                // create a new default custom game state
                var defaultGameState = new MainGameState();
                defaultGameState.BetAmount = GameConst.DefaultBet;
                defaultGameState.Balance = message.Balance;
                defaultGameState.Currency = message.Currency;

                // create a new permanent game session
                activeMainSession = await _fireworks.CreatePermanentGameSession(defaultGameState, message);

                // update session message with new game session data
                message.UpdateGameSession(activeMainSession);
            }

            return await _fireworks.SendSessionToClient(message);
        }

        public async Task<MessageResult> OnAuthReject(ErrorMessage error)
        {
            _logger.LogError($"authentication rejected: {error.ToJson()}");
            return await _fireworks.SendErrorToClient(error, ErrorCode.Authentication);
        }

        public async Task<MessageResult> OnDisconnected(BaseMessage message)
        {
            _logger.Log($"disconnected: {message.ToJson()}");
            return MessageResult.SuccessResult("successfully disconnected", message.ActionId);
        }
        
        private GameSession FindActiveMainSession(List<GameSession> gameSessions)
        {
            MainGameState mainGameState = null;
            var sortedList = gameSessions.OrderByDescending(g => g.CreatedAt);
            foreach (var session in sortedList)
            {
                mainGameState = session.ParseGameState<MainGameState>();
                if (mainGameState != null && mainGameState.Type == GameConst.MainStateType)
                {
                    return session;
                }
            }
            
            _logger.LogWarning($"No active Main Session found...");
            return null;
        }
    }
}