using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using DoofTroop.Wallet;
using Fireball.Fireworks.Models;
using Fireball.Fireworks.MultiplayerModule;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DoofTroop.Tests
{
    public class RaceReplayPersistenceTests
    {
        private static (RoundWalletStore Store, ReplayProxy Proxy) Fixture()
        {
            var multiplayer = DispatchProxy.Create<IMultiplayer, ReplayProxy>();
            return (new RoundWalletStore(multiplayer), (ReplayProxy)(object)multiplayer);
        }

        [Fact]
        public async Task ResultIsSavedUnderThePaymentSessionWithoutReplacingParticipantsOrLeakingCredentials()
        {
            var (store, proxy) = Fixture();
            var state = await store.Load("wallet");
            Assert.True(await store.SaveReplay("wallet", state, "replay-alice"));
            Assert.Equal(2, proxy.Writes.Count);
            var saved = proxy.Writes[0];
            Assert.Equal("race", saved.Session); Assert.Equal("replay-alice", saved.Replay);
            Assert.Equal("wallet", saved.State["Wallets"]["alice"].Value<string>());
            Assert.Equal("bob-wallet", saved.State["Wallets"]["bob"].Value<string>());
            Assert.True(saved.State["Frozen"].Value<bool>());
            var board = saved.State.ToObject<GameState>();
            Assert.Equal("round", board.CurrentRoundId); Assert.Equal("Settled", board.WalletPhase);
            Assert.Equal(20, board.LockedStakeCents);
            Assert.Null(saved.State["WalletContext"]); Assert.Null(saved.State["RoundContext"]);
            Assert.Null(saved.State["Balance"]); Assert.DoesNotContain("private-token", saved.State.ToString());
            Assert.Equal("wallet", proxy.Writes[1].Session);
            Assert.Equal(proxy.Writes[0].Replay, proxy.Writes[1].Replay);
        }

        [Theory]
        [InlineData("wrong-player", "round")]
        [InlineData("alice", "wrong-round")]
        public async Task ForeignPlayerOrRoundCannotWriteAReplay(string player, string round)
        {
            var (store, proxy) = Fixture(); var state = await store.Load("wallet");
            state.BoundPlayerId = player; state.CurrentRoundId = round;
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveReplay("wallet", state, "replay"));
            Assert.Empty(proxy.Writes); Assert.True(proxy.Released);
        }

        [Fact]
        public async Task BusyRaceDoesNotSaveAnUnlinkedPersonalSnapshot()
        {
            var (store, proxy) = Fixture(); var state = await store.Load("wallet"); proxy.Busy = true;
            await Assert.ThrowsAsync<WalletBusyException>(() => store.SaveReplay("wallet", state, "replay"));
            Assert.Empty(proxy.Writes);
        }

        [Fact]
        public async Task FailedRaceSaveReleasesItsLockAndCanBeRetried()
        {
            var (store, proxy) = Fixture(); var state = await store.Load("wallet"); proxy.FailRace = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveReplay("wallet", state, "replay"));
            Assert.True(proxy.Released); Assert.Single(proxy.Writes);
            proxy.FailRace = false;
            Assert.True(await store.SaveReplay("wallet", state, "replay"));
            Assert.Equal("wallet", proxy.Writes[2].Session);
        }

        [Fact]
        public async Task NonRaceSessionsKeepTheExistingReplayPath()
        {
            var (store, proxy) = Fixture(); var state = await store.Load("wallet"); state.RaceSessionId = null;
            Assert.True(await store.SaveReplay("wallet", state, "replay"));
            Assert.Equal("wallet", Assert.Single(proxy.Writes).Session);
        }

        [Fact]
        public async Task TwoParticipantsKeepSeparateReplayBoards()
        {
            var (store, proxy) = Fixture();
            var alice = await store.Load("wallet");
            alice.Currency = "USD"; alice.RoundContext = new BaseMessage { Currency="EUR" };
            Assert.True(await store.SaveReplay("wallet", alice, "alice-replay"));
            var bob = await store.Load("bob-wallet"); bob.BoundPlayerId="bob"; bob.LockedStakeCents=40;
            Assert.True(await store.SaveReplay("bob-wallet", bob, "bob-replay"));
            Assert.Equal("alice-replay", proxy.Writes[0].Replay);
            Assert.Equal("bob-replay", proxy.Writes[2].Replay);
            Assert.Equal(20, proxy.Writes[0].State["LockedStakeCents"].Value<long>());
            Assert.Equal(40, proxy.Writes[2].State["LockedStakeCents"].Value<long>());
            Assert.Equal("EUR", proxy.Writes[0].State["Currency"].Value<string>());
            Assert.Equal(proxy.Writes[0].State["Wallets"].ToString(), proxy.Writes[2].State["Wallets"].ToString());
        }

        [Fact]
        public async Task PersonalSaveFailureCanRetryTheSameRaceReplay()
        {
            var (store, proxy) = Fixture(); var state = await store.Load("wallet"); proxy.FailPersonal=true;
            Assert.False(await store.SaveReplay("wallet", state, "replay"));
            proxy.FailPersonal=false;
            Assert.True(await store.SaveReplay("wallet", state, "replay"));
            Assert.Equal(proxy.Writes[0].Replay, proxy.Writes[2].Replay);
            Assert.Equal(proxy.Writes[0].State.ToString(), proxy.Writes[2].State.ToString());
        }

        public class ReplayProxy : DispatchProxy
        {
            public bool Busy, FailRace, FailPersonal, Released;
            public readonly List<(string Session, string Replay, JObject State)> Writes = new();
            public readonly GameState Wallet = new() { RaceSessionId="race", CurrentRoundId="round",
                BoundPlayerId="alice", WalletPhase="Settled", LockedStakeCents=20,
                WalletContext=new BaseMessage { OperatorPlayerSession="private-token" } };
            public readonly RaceSessionState Race = new() { RoundId="round", Frozen=true,
                Wallets=new Dictionary<string,string> { ["alice"]="wallet",["bob"]="bob-wallet" } };
            protected override object Invoke(MethodInfo method, object[] args)
            {
                if (method.Name=="GetGameState" && method.IsGenericMethod)
                {
                    if (method.GetGenericArguments()[0]==typeof(GameState)) return Task.FromResult(Wallet);
                    if ((DateTime)args[2]<=DateTime.UtcNow) Released=true;
                    return Task.FromResult(Busy ? null : Race);
                }
                if (method.Name=="SaveGameStateForReplay")
                {
                    var session=(string)args[0];
                    Writes.Add((session,(string)args[2],JObject.FromObject(args[1])));
                    return Task.FromResult(session=="race" ? !FailRace : !FailPersonal);
                }
                throw new NotSupportedException(method.Name);
            }
        }
    }
}
