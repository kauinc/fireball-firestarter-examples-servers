using Fireball.Fireworks.Models;

namespace FruitsSample
{
    public class SpinRequest : BaseMessage
    {
        public long BetAmount;
        public Symbol[] TestSymbols;

        public SpinRequest()
        {
            Name = GameMessages.SPIN_REQUEST;
        }
    }
}