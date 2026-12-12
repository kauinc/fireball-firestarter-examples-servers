using Fireball.Fireworks.Models;

namespace BlackJackMultiplayer;

public class MatchSearchCancel : BaseMessage
{
    public long BetAmount;

    public MatchSearchCancel()
    {
        Name = GameMessages.SEARCH_MATCH_CANCEL;
    }
}