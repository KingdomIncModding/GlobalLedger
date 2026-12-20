using Assets.Source.Items;

namespace KingdomGlobalLedger.Verification
{
    internal sealed class CountingValuationItem : ItemType
    {
        internal int Valuations;
        internal CountingValuationItem() : base("fps_valuation_fixture") { }
        public override long GetSellValue(InventoryItem item) { Valuations++; return 100; }
    }
}
