using System.Collections.Generic;

namespace BlackJackMultiplayer
{

    public class MainGameState
    {
        public string Type = GameConst.MainStateType;
        public MatchSearchState SearchState = MatchSearchState.None;
        public long BetAmount;
        public long WinAmount;
        public long Balance;
        public string Currency;
    }
}