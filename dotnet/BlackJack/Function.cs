using System;
using System.Threading;
using System.Threading.Tasks;
using CloudNative.CloudEvents;
using Fireball.Fireworks;
using Fireball.Fireworks.Core;
using Fireball.Fireworks.IntegrationModule;
using Fireball.Fireworks.Models;
using Fireball.Fireworks.MultiplayerModule;
using Google.Cloud.Functions.Framework;
using Google.Cloud.Functions.Hosting;
using Google.Events.Protobuf.Cloud.PubSub.V1;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BlackJackMultiplayer
{
    public class Startup : FunctionsStartup
    {
        public override void ConfigureServices(WebHostBuilderContext context, IServiceCollection services)
        {
            services.AddFireworks();
            services.AddSingleton<IAuth, Auth>();
            services.AddSingleton<IGame, Game>();

            base.ConfigureServices(context, services);
        }
    }

    [FunctionsStartup(typeof(Startup))]
    public class Function : ICloudEventFunction<MessagePublishedData>
    {
        private readonly IFireballLogger _logger;
        private readonly IFireworks _fireworks;
        private readonly IAuth _auth;
        private readonly IGame _game;

        public Function(ILogger<Function> logger, IFireworks fireworks, IAuth auth, IGame game)
        {
            _logger = new FireballLogger(nameof(Function), logger);
            _fireworks = fireworks;
            _auth = auth;
            _game = game;
        }

        public async Task HandleAsync(CloudEvent cloudEvent, MessagePublishedData data, CancellationToken cancellationToken)
        {
            try
            {
                FireballLogger.LogLevel = LogLevel.Debug;
                
                string messageJson = data.Message?.TextData;
                ParseResult result = await _fireworks.ParseMessage(messageJson);
                MessageResult messageResult = await HandleMessage(result);
                if (messageResult != null && messageResult.IsError())
                {
                    _logger.LogError($"Result: {messageResult?.Message}");
                }
                else
                {
                    _logger.Log($"Result: {messageResult?.Message}");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError($"Exception: {ex}");
            }
        }
        
        private async Task<MessageResult> HandleMessage(ParseResult result)
        {
            if (result.IsSuccess)
            {
                switch (result.MessageName)
                {
                    case FireballConstants.MessagesNames.AUTHENTICATE:
                        return await _auth.TryAuth(result.ToMessage<AuthMessage>());
                    case FireballConstants.MessagesNames.SESSION:
                        return await _auth.OnAuthSuccess(result.ToMessage<SessionMessage>());
                    case FireballConstants.MessagesNames.AUTHENTICATE_REJECT:
                        return await _auth.OnAuthReject(result.ToMessage<ErrorMessage>());
                    case FireballConstants.MessagesNames.DISCONNECTED:
                        return await _auth.OnDisconnected(result.ToMessage<BaseMessage>());
                    
                    case GameMessages.SEARCH_MATCH_REQUEST:
                        return await _game.TrySearchMatch(result.ToMessage<MatchSearchRequest>());
                    case GameMessages.SEARCH_MATCH_CANCEL:
                        return await _game.CancelSearchMatch(result.ToMessage<MatchSearchCancel>());
                    case FireballConstants.MessagesNames.MULTIPLAYER_MATCH_START:
                        return await _game.TryStartMatch(result.ToMessage<MatchStartMessage>());
                    case FireballConstants.MessagesNames.BET_PLACED:
                        return await _game.OnBetPlaced(result.ToMessage<IntegrationBetPlaced>());
                    case FireballConstants.MessagesNames.BET_PLACE_REJECTED:
                        return await _game.OnBetRejected(result.ToMessage<ErrorMessage>());
                    case FireballConstants.MessagesNames.WINNING_PAID:
                        return await _game.OnWinConfirmed(result.ToMessage<IntegrationWinningPaid>());
                    case FireballConstants.MessagesNames.WINNING_PAY_REJECTED:
                        return await _game.OnWinRejected(result.ToMessage<ErrorMessage>());
                    
                    default:
                        return MessageResult.ErrorResult($"Undefined message with name = {result.MessageName}");
                }
            }

            return MessageResult.ErrorResult("Error Parse message...");
        }
    }
}