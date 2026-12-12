using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Fireball.Fireworks;
using Fireball.Fireworks.Core;
using Fireball.Fireworks.IntegrationModule;
using Fireball.Fireworks.Models;
using Fireball.Fireworks.MultiplayerModule;
using Fireball.Fireworks.Rng;
using Microsoft.Extensions.Logging;

namespace BlackJackMultiplayer
{
    public interface IGame
    {
        Task<MessageResult> TrySearchMatch(MatchSearchRequest message);
        Task<MessageResult> CancelSearchMatch(MatchSearchCancel message);
        Task<MessageResult> TryStartMatch(MatchStartMessage message);
        Task<MessageResult> OnBetPlaced(IntegrationBetPlaced message);
        Task<MessageResult> OnBetRejected(ErrorMessage message);
        Task<MessageResult> OnWinConfirmed(IntegrationWinningPaid message);
        Task<MessageResult> OnWinRejected(ErrorMessage message);
    }

    public class Game : IGame
    {
        private readonly IFireballLogger _logger;
        private readonly IFireworks _fireworks;
        private readonly IMultiplayer _multiplayer;
        private readonly IRng _fireballRng;
        
        public Game(ILogger<Game> logger, IFireworks fireworks, IMultiplayer multiplayer, IRng fireballRng)
        {
            _logger = new FireballLogger(nameof(Game), logger);
            _fireworks = fireworks;
            _multiplayer = multiplayer;
            _fireballRng = fireballRng;
        }

        public async Task<MessageResult> TrySearchMatch(MatchSearchRequest message)
        {
            _logger.Log($"search: request = {message.ToJson()}");
            var gameState = await _fireworks.GetGameState<MainGameState>(message.GameSession);
            if (gameState.SearchState != MatchSearchState.None)
            {
                var reason = $"Can't search match, status is {gameState.SearchState}";
                _logger.LogError($"search: error = {reason}");
                var error = new ErrorMessage(GameMessages.SEARCH_MATCH_ERROR, ErrorCode.Default, reason, message);
                return await _fireworks.SendErrorToClient(error);
            }
            
            var bets = new List<int>() { (int)message.BetAmount };
            var criteria = new List<string>();
            var settings = new Dictionary<string, string>();
            var result = await _multiplayer.StartSearchMatch(bets, criteria, GameConst.PlayersMinNum, GameConst.PlayersMaxNum, settings, message);
            if (result.IsSuccess())
            {
                gameState.SearchState = MatchSearchState.Searching;
                await _fireworks.SaveGameState(message.GameSession, gameState);
            }
            
            var matchSearchMessage = new MatchSearchResult(result.IsError() ? MatchSearchState.Failed : MatchSearchState.Searching, null, message);
            return await _fireworks.SendMessageToClient(matchSearchMessage);
        }

        public async Task<MessageResult> CancelSearchMatch(MatchSearchCancel message)
        {
            _logger.Log($"cancel: request = {message.ToJson()}");
            var gameState = await _fireworks.GetGameState<MainGameState>(message.GameSession);
            if (gameState.SearchState != MatchSearchState.Searching)
            {
                var reason = $"Can't cancel search match, status is {gameState.SearchState}";
                _logger.LogError($"search: error = {reason}");
                var error = new ErrorMessage(GameMessages.SEARCH_MATCH_ERROR, ErrorCode.Default, reason, message);
                return await _fireworks.SendErrorToClient(error);
            }

            var result = await _multiplayer.CancelSearchMatch(message.OperatorPlayerId, message);
            if (result.IsSuccess())
            {
                gameState.SearchState = MatchSearchState.None;
                await _fireworks.SaveGameState(message.GameSession, gameState);
            }
            
            var matchSearchMessage = new MatchSearchResult(result.IsError() ? MatchSearchState.Failed : MatchSearchState.Searching, null, message);
            return await _fireworks.SendMessageToClient(matchSearchMessage);
        }

        public async Task<MessageResult> TryStartMatch(MatchStartMessage message)
        {
            _logger.Log($"start: request = {message.ToJson()}");
            return await _multiplayer.BroadcastMessage(message.GetPlayers().Select(p => p.PlayerId).ToList(), message);
        }
        
        public async Task<MessageResult> OnBetPlaced(IntegrationBetPlaced message)
        {
            _logger.Log($"spin: betPlaced = {message.ToJson()}");

            var matchState = new MatchGameState();
            // send the result message to the game client
            var response = new MatchSearchResult(MatchSearchState.Completed, matchState,message);
            return await _fireworks.SendMessageToClient(response);
        }

        public async Task<MessageResult> OnBetRejected(ErrorMessage message)
        {
            _logger.LogError($"spin rejected: {message.ToJson()}");

            // send the error message to the client
            return await _fireworks.SendErrorToClient(message);
        }
        
        public async Task<MessageResult> OnWinConfirmed(IntegrationWinningPaid message)
        {
            _logger.Log($"win paid: {message.ToJson()}");
            return MessageResult.SuccessResult("Win confirmed", message.ActionId);
        }
        
        public async Task<MessageResult> OnWinRejected(ErrorMessage message)
        {
            _logger.LogError($"win pay rejected: {message.ToJson()}");
            return MessageResult.ErrorResult("Win pay rejected", message.ActionId);
        }
    }
}