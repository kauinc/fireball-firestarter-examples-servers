using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DoofTroop.Wallet;
using DoofTroop.Auth;
using DoofTroop.Messages;
using DoofTroop.Supabase;
using Fireball.Fireworks;
using Fireball.Fireworks.Core;
using Fireball.Fireworks.Models;
using Microsoft.Extensions.Logging;

namespace DoofTroop.Betting
{
    public interface IBettingHandler
    {
        Task<MessageResult> PlaceChip(PlaceChipRequest message);
        Task<MessageResult> RemoveChip(RemoveChipRequest message);
        Task<MessageResult> ClearBets(ClearBetsRequest message);
        Task<MessageResult> DoubleBets(DoubleBetsRequest message);
        Task<MessageResult> RepeatLast(RepeatLastRequest message);
        Task<MessageResult> UndoBets(UndoBetsRequest message);
        Task<MessageResult> SetComboPick(SetComboPickRequest message);
        Task<MessageResult> SetCrazyComboPicks(SetCrazyComboPicksRequest message);
        Task<MessageResult> CarryForward(CarryForwardRequest message);
    }

    public class BettingHandler : IBettingHandler
    {
        private readonly IFireballLogger _logger;
        private readonly IFireworks _fireworks;
        private readonly IWalletStore _wallet;
        private readonly RaceSessions _raceSessions;
        private readonly ISupabaseRoundsClient _rounds;

        public BettingHandler(
            ILogger<BettingHandler> logger,
            IFireworks fireworks,
            ISupabaseRoundsClient rounds, IWalletStore wallet = null, RaceSessions raceSessions = null)
        {
            _logger = new FireballLogger(nameof(BettingHandler), logger);
            _fireworks = fireworks;
            _wallet = wallet ?? new FireworksWalletStore(fireworks);
            _raceSessions = raceSessions;
            _rounds = rounds;
        }

        public async Task<MessageResult> PlaceChip(PlaceChipRequest message)
        {
            var (state, error) = await LoadEditableState(message, message.RoundId);
            if (error != null) return error;

            if (message.Target == null)
            {
                return await Reject(message, "Missing bet target.");
            }

            if (!BetIntegrity.IsValidTarget(message.Target))
            {
                return await Reject(message, "Invalid bet target.");
            }

            if (!BetMode.IsAllowedChipValue(message, message.ChipValue))
            {
                return await Reject(message, "Invalid chip value.");
            }

            if (message.Target.Type == Constants.BetTargetTypes.Combo && state.ComboPick == null)
            {
                return await Reject(message, "Combo pick is required before placing a combo bet.");
            }

            if (message.Target.Type == Constants.BetTargetTypes.CrazyCombo
                && !BetMath.IsCrazyComboComplete(state.CrazyComboPicks))
            {
                return await Reject(message, "Crazy combo picks are incomplete.");
            }

            var metal = string.IsNullOrWhiteSpace(message.Metal) ? "gold" : message.Metal;
            if (metal is not ("gold" or "silver" or "bronze"))
                return await Reject(message, "Invalid chip metal.");

            PushUndo(state);
            var key = BetMath.BetTargetKey(message.Target);
            var existing = state.PendingBets.FirstOrDefault(b => b.Key == key);
            if (existing == null)
            {
                existing = new PlayerBet
                {
                    Id = NextBetId(state),
                    Key = key,
                    Target = BetMath.CloneTarget(message.Target),
                    Positions = message.Positions?.ToList()
                                ?? BetMath.PositionsForMetal(metal).ToList(),
                    Chips = new List<ChipFace>()
                };
                state.PendingBets.Add(existing);
            }

            var chips = existing.Chips.ToList();
            chips.Add(new ChipFace { Metal = metal, Value = message.ChipValue, Count = 1 });
            existing.Chips = BetMath.MergeChipsForTarget(existing.Target, chips);
            existing.Positions = BetMath.IsComboBarTarget(existing.Target)
                ? Constants.Places.All.ToList()
                : existing.Chips.SelectMany(c => BetMath.PositionsForMetal(c.Metal)).Distinct().ToList();

            var maxPerTarget = BetMode.MaxBetPerTarget(message);
            if (BetMath.StackTotal(existing.Chips) > maxPerTarget)
            {
                state.UndoStack.RemoveAt(state.UndoStack.Count - 1);
                return await Reject(message, $"Max bet per target is {maxPerTarget}.");
            }

            if (BetIntegrity.ValidateRoundStake(state) is { } capError)
                return await Reject(message, capError);
            MarkPending(state, message.RoundId);
            await SaveBoard(message, state);
            return await _fireworks.SendMessageToClient(new BetsUpdatedResponse(message, state));
        }

        public async Task<MessageResult> RemoveChip(RemoveChipRequest message)
        {
            var (state, error) = await LoadEditableState(message, message.RoundId);
            if (error != null) return error;

            var bet = state.PendingBets.FirstOrDefault(b => b.Id == message.BetId);
            if (bet == null)
            {
                return await Reject(message, "Bet not found.");
            }

            PushUndo(state);
            if (!string.IsNullOrWhiteSpace(message.Metal))
            {
                bet.Chips = bet.Chips.Where(c => c.Metal != message.Metal).ToList();
            }
            else
            {
                bet.Chips.Clear();
            }

            if (bet.Chips.Count == 0)
            {
                state.PendingBets.Remove(bet);
            }

            MarkPending(state, message.RoundId);
            await SaveBoard(message, state);
            return await _fireworks.SendMessageToClient(new BetsUpdatedResponse(message, state));
        }

        public async Task<MessageResult> ClearBets(ClearBetsRequest message)
        {
            var (state, error) = await LoadEditableState(message, message.RoundId);
            if (error != null) return error;

            PushUndo(state);
            state.PendingBets.Clear();
            state.ComboPick = null;
            state.CrazyComboPicks = EmptyCrazyPicks();
            MarkPending(state, message.RoundId);
            await SaveBoard(message, state);
            return await _fireworks.SendMessageToClient(new BetsUpdatedResponse(message, state));
        }

        public async Task<MessageResult> DoubleBets(DoubleBetsRequest message)
        {
            var (state, error) = await LoadEditableState(message, message.RoundId);
            if (error != null) return error;

            PushUndo(state);
            var allowed = BetMode.AllowedChipFaces(message);
            foreach (var bet in state.PendingBets)
            {
                bet.Chips = BetMath.MergeChipsForTarget(
                    bet.Target,
                    bet.Chips.Select(c =>
                    {
                        var doubled = BetMath.RoundMoney(c.Value * 2);
                        var snapped = BetMode.SnapToNearestFace(allowed, doubled);
                        return new ChipFace
                        {
                            Metal = c.Metal,
                            Value = snapped,
                            Count = c.Count
                        };
                    }));

                var maxDouble = BetMode.MaxBetPerTarget(message);
                if (BetMath.StackTotal(bet.Chips) > maxDouble)
                {
                    state.UndoStack.RemoveAt(state.UndoStack.Count - 1);
                    return await Reject(message, $"Doubling would exceed max bet {maxDouble}.");
                }
            }

            if (BetIntegrity.ValidateRoundStake(state) is { } capError)
                return await Reject(message, capError);
            MarkPending(state, message.RoundId);
            await SaveBoard(message, state);
            return await _fireworks.SendMessageToClient(new BetsUpdatedResponse(message, state));
        }

        public async Task<MessageResult> RepeatLast(RepeatLastRequest message)
        {
            var (state, error) = await LoadEditableState(message, message.RoundId);
            if (error != null) return error;

            if (state.LastRoundBets == null || state.LastRoundBets.Count == 0)
            {
                return await Reject(message, "No previous bets to repeat.");
            }

            PushUndo(state);
            state.PendingBets = state.LastRoundBets.Select(b =>
            {
                var clone = BetMath.CloneBet(b);
                clone.Id = NextBetId(state);
                return clone;
            }).ToList();

            var boardError = BetIntegrity.ValidatePendingBoard(state, message);
            if (boardError != null)
            {
                state.UndoStack.RemoveAt(state.UndoStack.Count - 1);
                return await Reject(message, boardError);
            }

            if (BetIntegrity.ValidateRoundStake(state) is { } capError)
                return await Reject(message, capError);
            MarkPending(state, message.RoundId);
            await SaveBoard(message, state);
            return await _fireworks.SendMessageToClient(new BetsUpdatedResponse(message, state));
        }

        public async Task<MessageResult> UndoBets(UndoBetsRequest message)
        {
            var (state, error) = await LoadEditableState(message, message.RoundId);
            if (error != null) return error;

            if (state.UndoStack == null || state.UndoStack.Count == 0)
            {
                return await Reject(message, "Nothing to undo.");
            }

            var snapshot = state.UndoStack[^1];
            state.UndoStack.RemoveAt(state.UndoStack.Count - 1);
            state.PendingBets = BetMath.CloneBets(snapshot.Bets);
            state.ComboPick = snapshot.ComboPick == null
                ? null
                : new ComboPick { Kind = snapshot.ComboPick.Kind, Key = snapshot.ComboPick.Key };
            state.CrazyComboPicks = snapshot.CrazyComboPicks != null
                ? snapshot.CrazyComboPicks.ToDictionary(
                    kv => kv.Key,
                    kv => kv.Value == null
                        ? null
                        : new CrazyComboSlot { Color = kv.Value.Color, Pattern = kv.Value.Pattern })
                : EmptyCrazyPicks();

            if (BetIntegrity.ValidateRoundStake(state) is { } capError)
                return await Reject(message, capError);
            MarkPending(state, message.RoundId);
            await SaveBoard(message, state);
            return await _fireworks.SendMessageToClient(new BetsUpdatedResponse(message, state));
        }

        public async Task<MessageResult> SetComboPick(SetComboPickRequest message)
        {
            var (state, error) = await LoadEditableState(message, message.RoundId);
            if (error != null) return error;

            if (!BetIntegrity.IsValidComboPick(message.ComboPick))
            {
                return await Reject(message, "Invalid combo pick.");
            }

            PushUndo(state);
            state.ComboPick = message.ComboPick;
            MarkPending(state, message.RoundId);
            await SaveBoard(message, state);
            return await _fireworks.SendMessageToClient(new BetsUpdatedResponse(message, state));
        }

        public async Task<MessageResult> SetCrazyComboPicks(SetCrazyComboPicksRequest message)
        {
            var (state, error) = await LoadEditableState(message, message.RoundId);
            if (error != null) return error;

            if (!BetIntegrity.IsValidCrazyComboPicks(message.CrazyComboPicks))
            {
                return await Reject(message, "Invalid crazy combo picks.");
            }

            PushUndo(state);
            state.CrazyComboPicks = message.CrazyComboPicks ?? EmptyCrazyPicks();
            MarkPending(state, message.RoundId);
            await SaveBoard(message, state);
            return await _fireworks.SendMessageToClient(new BetsUpdatedResponse(message, state));
        }

        public async Task<MessageResult> CarryForward(CarryForwardRequest message)
        {
            var (state, error) = await LoadEditableState(message, message.RoundId);
            if (error != null) return error;

            // Ignore client Bets вЂ” only server CarryForwardBets may be restored.
            PushUndo(state);
            var source = state.CarryForwardBets ?? new List<PlayerBet>();

            state.PendingBets = source.Select(b =>
            {
                var clone = BetMath.CloneBet(b);
                clone.Id = NextBetId(state);
                return clone;
            }).ToList();

            if (message.ComboPick != null)
            {
                if (!BetIntegrity.IsValidComboPick(message.ComboPick))
                {
                    state.UndoStack.RemoveAt(state.UndoStack.Count - 1);
                    return await Reject(message, "Invalid combo pick.");
                }

                state.ComboPick = message.ComboPick;
            }

            if (message.CrazyComboPicks != null)
            {
                if (!BetIntegrity.IsValidCrazyComboPicks(message.CrazyComboPicks))
                {
                    state.UndoStack.RemoveAt(state.UndoStack.Count - 1);
                    return await Reject(message, "Invalid crazy combo picks.");
                }

                state.CrazyComboPicks = message.CrazyComboPicks;
            }

            var boardError = BetIntegrity.ValidatePendingBoard(state, message);
            if (boardError != null)
            {
                state.UndoStack.RemoveAt(state.UndoStack.Count - 1);
                return await Reject(message, boardError);
            }

            if (BetIntegrity.ValidateRoundStake(state) is { } capError)
                return await Reject(message, capError);
            MarkPending(state, message.RoundId);
            await SaveBoard(message, state);
            return await _fireworks.SendMessageToClient(new BetsUpdatedResponse(message, state));
        }

        private async Task<(GameState state, MessageResult error)> LoadEditableState(
            BaseMessage message,
            string roundId)
        {
            if (string.IsNullOrWhiteSpace(roundId))
            {
                return (null, await Reject(message, "roundId is required."));
            }

            var validation = await _fireworks.ValidateMessage(message);
            if (!validation.IsValid) return (null, validation.ErrorSentResult);

            var round = await _rounds.GetRoundByIdAsync(roundId);
            if (round == null)
            {
                return (null, await Reject(message, "Round not found."));
            }

            var channelError = RoundAccess.ValidateChannel(round);
            if (channelError != null)
            {
                return (null, await Reject(message, channelError));
            }

            if (!round.IsBettingOpen())
            {
                return (null, await Reject(message, "Betting is closed for this round."));
            }

            GameState state;
            try
            {
                state = await _wallet.Load(message.GameSession) ?? new GameState();
            }
            catch (WalletBusyException error)
            {
                return (null, await Reject(message, error.Message));
            }
            if (state.RoundContext != null && !SessionGuard.IsCurrentCurrency(state, state.RoundContext)
                && state.WalletPhase is not (Constants.WalletPhase.Idle or Constants.WalletPhase.Settled
                    or Constants.WalletPhase.Refunded or Constants.WalletPhase.Rejected))
                return (null, await Reject(message, "Previous currency round is awaiting settlement."));
            var bindError = SessionGuard.ValidateAndApply(state, message);
            if (bindError != null)
            {
                return (null, await Reject(message, bindError));
            }

            if (_wallet is RoundWalletStore)
            {
                if (state.WalletContext == null
                    || !System.String.Equals(state.BoundPlayerId, message.PlayerId, System.StringComparison.Ordinal)
                    || !System.String.Equals(state.WalletContext.GameSession, message.GameSession, System.StringComparison.Ordinal)
                    || !System.String.Equals(state.WalletContext.OperatorId, message.OperatorId, System.StringComparison.Ordinal)
                    || !System.String.Equals(state.WalletContext.OperatorPlayerId, message.OperatorPlayerId, System.StringComparison.Ordinal)
                    || !System.String.Equals(state.WalletContext.OperatorPlayerSession, message.OperatorPlayerSession, System.StringComparison.Ordinal))
                {
                    return (null, await Reject(message, "Re-authenticate to place bets."));
                }

                var actionId = message.ActionId;
                var name = message.Name;
                var timestamp = message.MessageTimestamp;
                var sequence = message.MessageClientDeviceSequence;
                message.CopyBaseParams(state.WalletContext);
                message.ActionId = actionId;
                message.Name = name;
                message.MessageTimestamp = timestamp;
                message.MessageClientDeviceSequence = sequence;
            }

            // Always block edits while wallet is claimed вЂ” regardless of roundId.
            if (state.WalletPhase is Constants.WalletPhase.Locking
                or Constants.WalletPhase.Locked
                or Constants.WalletPhase.Paying
                or Constants.WalletPhase.Refunding)
            {
                return (null, await Reject(message, $"Cannot edit bets in phase {state.WalletPhase}."));
            }

            if (state.CurrentRoundId != roundId && state.WalletPhase == Constants.WalletPhase.Pending)
                return (null, await Reject(message, "Previous round is awaiting settlement."));

            if (!string.IsNullOrEmpty(state.CurrentRoundId)
                && state.CurrentRoundId != roundId
                && state.WalletPhase is Constants.WalletPhase.Idle
                    or Constants.WalletPhase.Pending
                    or Constants.WalletPhase.Settled
                    or Constants.WalletPhase.Refunded
                    or Constants.WalletPhase.Rejected)
            {
                // New betting round вЂ” reset board for the new id.
                state.PendingBets = new List<PlayerBet>();
                state.UndoStack = new List<UndoSnapshot>();
                state.ComboPick = null;
                state.CrazyComboPicks = EmptyCrazyPicks();
                state.WalletPhase = Constants.WalletPhase.Idle;
                state.OperatorBetId = null;
                state.FireworksBetId = null;
                state.FireworksRoundId = null;
                state.LockedBets = new List<PlayerBet>();
                state.LockedStakeCents = 0;
                state.LockedBetsHash = null;
                state.LastSettlement = null;
                state.PendingWinCents = 0;
                state.SettleActionId = null;
                state.LastWinId = null;
                state.RaceSessionId = null;
                if (state.RoundContext != null && !SessionGuard.IsCurrentCurrency(state, state.RoundContext))
                {
                    state.LastRoundBets.Clear();
                    state.CarryForwardBets.Clear();
                }
                state.RoundContext = null;
                state.AppliedBetActions.Clear();
            }

            state.AppliedBetActions ??= new HashSet<string>(System.StringComparer.Ordinal);
            if (!System.Guid.TryParse(message.ActionId, out var action))
                return (null, await Reject(message, "Invalid bet action id."));
            if (state.AppliedBetActions.Contains(action.ToString("D")))
                return (null, await _fireworks.SendMessageToClient(new BetsUpdatedResponse(message, state)));
            if (state.AppliedBetActions.Count >= 4096)
                return (null, await Reject(message, "Bet action limit reached for this round."));
            state.AppliedBetActions.Add(action.ToString("D"));

            state.CurrentRoundId = roundId;
            state.RoundStatusSnapshot = round.Status;
            return (state, null);
        }

        private async Task SaveBoard(BaseMessage message, GameState state)
        {
            if (state.WalletPhase == Constants.WalletPhase.Pending && state.RoundContext == null)
                state.RoundContext = state.WalletContext;
            if (_raceSessions != null && state.WalletPhase == Constants.WalletPhase.Pending && state.RaceSessionId == null)
                await _raceSessions.Register(message, state);
            await _wallet.SaveRequired(message.GameSession, state);
        }

        private static void MarkPending(GameState state, string roundId)
        {
            state.CurrentRoundId = roundId;
            state.WalletPhase = state.PendingBets.Count > 0
                ? Constants.WalletPhase.Pending
                : Constants.WalletPhase.Idle;
        }

        private static void PushUndo(GameState state)
        {
            state.UndoStack ??= new List<UndoSnapshot>();
            state.UndoStack.Add(new UndoSnapshot
            {
                Bets = BetMath.CloneBets(state.PendingBets),
                ComboPick = state.ComboPick == null
                    ? null
                    : new ComboPick { Kind = state.ComboPick.Kind, Key = state.ComboPick.Key },
                CrazyComboPicks = state.CrazyComboPicks?.ToDictionary(
                    kv => kv.Key,
                    kv => kv.Value == null
                        ? null
                        : new CrazyComboSlot { Color = kv.Value.Color, Pattern = kv.Value.Pattern })
            });

            while (state.UndoStack.Count > Constants.MaxUndo)
            {
                state.UndoStack.RemoveAt(0);
            }
        }

        private static string NextBetId(GameState state)
        {
            state.BetSequence += 1;
            return $"bet-{state.BetSequence}";
        }

        private static Dictionary<string, CrazyComboSlot> EmptyCrazyPicks() =>
            Constants.Places.All.ToDictionary(p => p, _ => (CrazyComboSlot)null);

        private async Task<MessageResult> Reject(BaseMessage message, string text)
        {
            _logger.LogError(text);
            return await _fireworks.SendErrorToClient(
                new ErrorMessage(
                    Constants.Messages.BetsRejected,
                    ErrorCode.InGame,
                    text,
                    message));
        }
    }
}
