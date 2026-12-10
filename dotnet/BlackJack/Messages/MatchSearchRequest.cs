using Fireball.Fireworks.Models;

namespace BlackJackMultiplayer
{
    public class MatchSearchRequest : BaseMessage
    {
        public long BetAmount;

        public MatchSearchRequest()
        {
            Name = GameMessages.SEARCH_MATCH_REQUEST;
        }
    }
}