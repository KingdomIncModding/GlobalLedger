using KingdomFoundation.Api;
using System.Collections.Generic;

namespace KingdomGlobalLedger
{
    internal sealed class LedgerFrame
    {
        internal WorkspaceObject Element;
        internal LedgerFrame Parent;
        internal GameKingdom Player;
        internal LedgerObservationPlan Plan;
        internal bool CaptureOutputs;
        internal bool CustomNode;
        internal readonly decimal[] Income = new decimal[9], Spending = new decimal[9], Tray = new decimal[9];
        internal int CurrencyMask;
        internal HashSet<GameInventoryItem> OutputsBefore;
        internal readonly List<(GameInventoryItem item, GameItemType type)> VisitorsBefore = new List<(GameInventoryItem, GameItemType)>();
        internal readonly List<GameInventoryItem> ConsumedCandidates = new List<GameInventoryItem>();
        internal readonly HashSet<GameInventoryItem> RemainingVisitors = new HashSet<GameInventoryItem>();
        internal readonly Dictionary<string, decimal> Produced = new Dictionary<string, decimal>(), Consumed = new Dictionary<string, decimal>();

        internal void AddIncome(int currency, decimal amount)
        {
            if (amount == 0m) return;
            Income[currency] = LedgerMath.AddSaturated(Income[currency], amount);
            CurrencyMask |= 1 << currency;
        }

        internal void AddSpending(int currency, decimal amount)
        {
            if (amount == 0m) return;
            Spending[currency] = LedgerMath.AddSaturated(Spending[currency], amount);
            CurrencyMask |= 1 << currency;
        }

        internal void ResetCurrency()
        {
            if (CurrencyMask == 0) return;
            for (int c = 0; c < Income.Length; c++)
                if ((CurrencyMask & (1 << c)) != 0) { Income[c] = 0; Spending[c] = 0; }
            CurrencyMask = 0;
        }
    }
}
