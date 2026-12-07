using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CloudNative.CloudEvents;
using DoofTroop.Auth;
using DoofTroop.Betting;
using DoofTroop.Cancel;
using DoofTroop.Lock;
using DoofTroop.Paytable;
using DoofTroop.Settlement;
using DoofTroop.Supabase;
using DoofTroop.Wallet;
using Fireball.Fireworks;
using Fireball.Fireworks.Core;
using Fireball.Fireworks.Models;
using Google.Cloud.Functions.Framework;
using Google.Cloud.Functions.Hosting;
using Fireball.Fireworks.MultiplayerModule;
using Google.Events.Protobuf.Cloud.PubSub.V1;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace DoofTroop
{
    public class Startup : FunctionsStartup
    {
        public override void ConfigureServices(WebHostBuilderContext context, IServiceCollection services)
        {
            services.AddFireworks();
            // SDK logging can include full session and integration messages.
            services.AddLogging(logging => logging.AddFilter("Fireball.Fireworks", LogLevel.None));
            services.AddSingleton<RoundWalletStore>();
            services.AddSingleton<IWalletStore>(provider => provider.GetRequiredService<RoundWalletStore>());
            services.AddSingleton<RoundRecovery>();
            services.AddSingleton<RoundWalletWorker>();
            services.AddSingleton<RaceSessions>();
            services.AddHttpClient<ISupabaseRoundsClient, SupabaseRoundsClient>();
            services.AddSingleton<IPaytableService, PaytableService>();
            services.AddSingleton<IAuth, Auth.Auth>();
            services.AddSingleton<IBettingHandler, BettingHandler>();
            services.AddSingleton<ILockHandler, LockHandler>();
            services.AddSingleton<ISettlementHandler, SettlementHandler>();
            services.AddSingleton<ICancelHandler, CancelHandler>();
            services.AddSingleton<IGame, Game>();

            base.ConfigureServices(context, services);
        }

    }

    [FunctionsStartup(typeof(Startup))]
    public class Function : ICloudEventFunction<MessagePublishedData>
    {
        private readonly ILogger _logger;
        private readonly IFireworks _fireworks;
        private readonly IGame _game;
        private readonly RoundWalletWorker _worker;
        private readonly RoundWalletStore _wallet;
        private readonly RoundRecovery _recovery;

        public Function(ILogger<Function> logger, IFireworks fireworks, IGame game, RoundWalletWorker worker, RoundWalletStore wallet, RoundRecovery recovery = null)
        {
            _logger = logger;
            _fireworks = fireworks;
            _game = game;
            _worker = worker;
            _wallet = wallet;
            _recovery = recovery;
        }

        public async Task HandleAsync(
            CloudEvent cloudEvent,
            MessagePublishedData data,
            CancellationToken cancellationToken)
        {
            if (cloudEvent.Type != "google.cloud.pubsub.topic.v1.messagePublished") return;
            var source = cloudEvent.Source?.OriginalString;
            await using var walletOperation = _wallet.BeginOperation();

            try
            {
                var messageJson = data.Message?.TextData;
                if (string.IsNullOrWhiteSpace(messageJson)) return;
                JObject envelope;
                try
                {
                    envelope = JObject.Parse(messageJson, new JsonLoadSettings
                    {
                        DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error
                    });
                }
                catch (Newtonsoft.Json.JsonException)
                {
                    return;
                }
                if (envelope.Properties().GroupBy(property => property.Name, StringComparer.OrdinalIgnoreCase)
                    .Any(group => group.Count() > 1)) return;
                var token = envelope["Name"] ?? envelope["name"];
                if (token?.Type != JTokenType.String) return;
                var name = token.Value<string>();
                if (!MatchesGameTopic(source, ReadString(envelope, "GameId"), ReadString(envelope, "Environment"))) return;
                if (name == RoundRecovery.MessageName)
                {
                    // Monitoring requests have GameSessionId and ledger RoundId; they
                    // are not browser BaseMessages and must not go through SDK parsing.
                    // Recovery independently checks every identifier against durable state.
                    if (_recovery == null) throw new InvalidOperationException("Recovery handler unavailable.");
                    var recovered = await _recovery.Run(envelope.ToObject<MonitoringCloseRoundRequest>(), cancellationToken);
                    _logger.LogInformation("[DoofTroop] Recovery processed. Success: {Success}", recovered?.IsSuccess() == true);
                    return;
                }
                if (name == RoundWalletWorker.CallbackName)
                {
                    var sessionId = ReadString(envelope, "GameSession");
                    if (Guid.TryParseExact(sessionId, "D", out _))
                        await _worker.Run(new BaseMessage
                        {
                            GameSession = sessionId,
                            GameId = ReadString(envelope, "GameId"),
                            Environment = ReadString(envelope, "Environment")
                        }, cancellationToken);
                    return;
                }
                if (!Game.AcceptsMessage(name)) return;
                // Fireball's router restricts payment callback names to Core senders.
                // A delayed payment callback can still resolve its exact operation. The SDK's
                // generic parser discards messages older than five minutes.
                var result = Game.IsPaymentCallback(name)
                    ? new ParseResult(name, null, null, envelope, new FireballLogger(nameof(Function), _logger))
                    : await _fireworks.ParseMessage(messageJson);
                if (result?.MessageName != name) return;
                var messageResult = await _game.SwitchMessage(result);

                _logger.LogInformation(
                    "[DoofTroop] Event processed. Success: {Success}",
                    messageResult?.IsSuccess() == true);
            }
            catch (Exception ex)
            {
                _logger.LogError("[DoofTroop] Event processing failed ({ErrorType}).", ex.GetType().Name);
                throw;
            }
        }

        private static string ReadString(JObject envelope, string property)
        {
            var token = envelope.GetValue(property, StringComparison.OrdinalIgnoreCase);
            return token?.Type == JTokenType.String ? token.Value<string>() : null;
        }

        internal static bool MatchesGameTopic(string source, string gameId, string environment)
        {
            const string prefix = "//pubsub.googleapis.com/projects/";
            if (source?.StartsWith(prefix, StringComparison.Ordinal) != true
                || !Guid.TryParseExact(gameId, "D", out _)
                || environment is not ("development" or "staging" or "production"))
                return false;

            var resource = source[prefix.Length..].Split('/');
            return resource.Length == 3 && resource[0].Length > 0 && resource[1] == "topics"
                && resource[2] == $"game-{gameId}-{environment}";
        }
    }
}
