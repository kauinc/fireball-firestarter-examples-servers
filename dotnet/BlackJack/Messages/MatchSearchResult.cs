using Fireball.Fireworks.Models;

namespace BlackJackMultiplayer
{
    public enum MatchSearchState
    {
        None = 0,
        Searching = 1,
        Completed = 2,
        Failed = 3,
        Canceling = 4,
        Cancelled = 5,
    }
    
    public class MatchSearchResult : BaseMessage
    {
        public MatchSearchState State;
        public MatchGameState GameState;
        
        public MatchSearchResult(MatchSearchState state, MatchGameState gameState, BaseMessage baseMessage)
        {
            CopyBaseParams(baseMessage);

            Name = GameMessages.SEARCH_MATCH_RESULT;
            State = state;
            GameState = gameState;
        }
    }
}