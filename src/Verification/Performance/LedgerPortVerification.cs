using System;
using System.Linq;
using Assets.Source.Flow;
using Assets.Source.Flow.Elements;
using Assets.Source.Items;
using Assets.Source.Player;
using HarmonyLib;
using KingdomFoundation.Api;

namespace KingdomGlobalLedger.Verification
{
    internal static class LedgerPortVerification
    {
        internal static void Run(GlobalLedgerPlugin plugin, Action<bool, string> check)
        {
            var player = new GamePlayer(); var flow = new FlowDiagram(); player.Flows.Add(flow); GamePlayer.Current = player; plugin.EnsurePlayer();
            var first = FlowElement.Create("Ledger"); var second = FlowElement.Create("Ledger"); var receiver = new Collector();
            flow.Elements.Add(first); flow.Elements.Add(second); flow.Elements.Add(receiver);
            var middle = new FlowPipe(); middle.Connect(first.Outputs[0], second.Inputs[0]);
            var exit = new FlowPipe(); exit.Connect(second.Outputs[0], receiver.Inputs[0]);
            flow.Pipes.Add(middle); flow.Pipes.Add(exit);
            var item = new InventoryItem((ItemType)"iron_ore");
            check(first.Inputs[0].CanAcceptItem(item), "FPS: filtered Ledger acceptance resolves a two-ledger chain");
            check(first.Inputs[0].InputItem(item) && ReferenceEquals(receiver.Inputs[0].BufferedItems.Single(), item), "FPS: filtered Ledger delivery forwards the exact item to its destination");
            check(first.IO.Concat(second.IO).All(port => port.BufferedItems.Count == 0), "FPS: chained Ledgers retain zero item storage");
            var next = new InventoryItem((ItemType)"iron_ore");
            check(!first.Inputs[0].CanAcceptItem(next) && !first.Inputs[0].InputItem(next), "FPS: filtered Ledger hooks preserve destination backpressure");
            receiver.Inputs[0].BufferedItems.Clear();
            check(receiver.Inputs[0].CanAcceptItem(next) && receiver.Inputs[0].InputItem(next), "FPS: unrelated vanilla ports keep native acceptance and delivery");
            exit.ConnectedInput.ConnectedPipe = null; exit.ConnectedOutput.ConnectedPipe = null;
            exit.Connect(second.Outputs[0], first.Inputs[0]);
            check(!first.Inputs[0].CanAcceptItem(new InventoryItem((ItemType)"iron_ore")), "FPS: filtered Ledger hooks preserve cycle rejection");
            foreach (var port in flow.Elements.SelectMany(element => element.IO)) port.ConnectedPipe = null;
            flow.Pipes.Clear(); flow.Elements.Clear();
            var observer = AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetType("KingdomLedger.LedgerObserver", false)).First(type => type != null);
            AccessTools.Method(observer, "RefreshActiveState").Invoke(null, null);
            check(!(bool)AccessTools.PropertyGetter(observer, "IsActivityActive").Invoke(null, null), "FPS: removing the last Ledger stops chain instrumentation");
        }
    }
}
