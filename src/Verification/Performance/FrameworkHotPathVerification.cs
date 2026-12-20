using System;
using System.Linq;
using System.Reflection;
using Assets.Source.Flow;
using Assets.Source.Flow.Elements;
using Assets.Source.Items;
using Assets.Source.Player;
using HarmonyLib;
using KingdomFoundation.Api;

namespace KingdomGlobalLedger.Verification
{
    internal static class FrameworkHotPathVerification
    {
        static int calls, frames;
        static void CountCall() => calls++;
        static void CountFrame() => frames++;
        static bool SkipArmory() => false;

        internal static void Run(GlobalLedgerPlugin plugin, Action<bool, string> check)
        {
            var player = new GamePlayer();
            var flow = new FlowDiagram(); player.Flows.Add(flow); GamePlayer.Current = player; plugin.EnsurePlayer();
            var collector = new Collector(); flow.Elements.Add(collector);
            var kingdom = FoundationApi.Kingdom;
            var element = kingdom.Workspaces[0].Buildings[0];
            VerifySnapshots(player, collector, kingdom, element, check);
            VerifyCurrencies(player, kingdom, check);
            VerifyCurrencyScopes(plugin, player, check);
            VerifyGuards(collector, element, check);
            VerifyFilteredScopes(collector, element, check);
            VerifyArmoryInterest(player, check);
            VerifyPortFilters(collector, element, check);
        }

        static void VerifySnapshots(GamePlayer player, Collector collector, GameKingdom kingdom, WorkspaceObject element, Action<bool, string> check)
        {
            var workspaces = kingdom.Workspaces; var ports = element.IO;
            bool same = true;
            for (int i = 0; i < 1000; i++) same &= ReferenceEquals(workspaces, kingdom.Workspaces) && ReferenceEquals(ports, element.IO);
            check(same, "FPS: 1000 unchanged workspace and IO reads reuse their stable snapshots");
            player.Flows.Add(new FlowDiagram());
            check(workspaces.Count == 1 && kingdom.Workspaces.Count == 2 && !ReferenceEquals(workspaces, kingdom.Workspaces), "FPS: workspace additions refresh only the current snapshot");
            var previous = kingdom.Workspaces;
            player.Flows[1] = new FlowDiagram();
            check(!ReferenceEquals(previous[1], kingdom.Workspaces[1]) && !ReferenceEquals(previous, kingdom.Workspaces), "FPS: same-count workspace replacements invalidate snapshots");
            var input = new FlowInput(collector, collector.Inputs.Count);
            collector.Inputs.Add(input);
            check(ports.Count == 3 && element.IO.Count == 4, "FPS: port additions preserve retained IO snapshots");
            var beforeReplace = element.IO;
            collector.Inputs[0] = new FlowInput(collector, 0);
            check(!ReferenceEquals(beforeReplace[0], element.IO[0]) && ReferenceEquals(beforeReplace[1], element.IO[1]), "FPS: same-count port replacement refreshes exact identities");
            var beforeReverse = element.IO;
            collector.Inputs.Reverse();
            check(element.IO[0] == beforeReverse[2] && element.IO[2] == beforeReverse[0], "FPS: port snapshot follows native reordering");
            collector.Inputs.Reverse(); collector.Inputs.RemoveAt(2);
            check(element.IO.Count == 3 && element.IO[2].IsOutput, "FPS: port removal preserves input-before-output ordering");
            check(element.Inputs[0].BelongsTo(element) && !element.Inputs[0].BelongsTo(null)
                && !element.Inputs[0].BelongsTo(kingdom.Workspaces[0].Buildings.LastOrDefault(value => value != element)), "FPS: parent identity comparisons avoid descriptive catalog access");
        }

        static void VerifyCurrencies(GamePlayer player, GameKingdom kingdom, Action<bool, string> check)
        {
            foreach (GameCurrency value in Enum.GetValues(typeof(GameCurrency)))
            {
                var native = (Currency)Enum.Parse(typeof(Currency), value.ToString());
                long before = player.GetCurrency(native);
                kingdom.AddCurrency((int)value, 11);
                check(player.GetCurrency(native) == before + 11 && kingdom.GetCurrency((int)value) == before + 11, "FPS: cached native currency mapping preserves " + value);
            }
            bool rejected = false;
            try { kingdom.GetCurrency(-1); } catch (ArgumentException) { rejected = true; }
            check(rejected, "FPS: cached currency mapping rejects invalid slots");
        }

        static void VerifyCurrencyScopes(GlobalLedgerPlugin plugin, GamePlayer player, Action<bool, string> check)
        {
            var machine = new LedgerFixtureNode(); player.Flows[0].Elements.Add(machine);
            var element = FoundationApi.Kingdom.Workspaces[0].Buildings.Last();
            var frame = LedgerObserver.Begin(element);
            foreach (GameCurrency currency in Enum.GetValues(typeof(GameCurrency)))
            {
                var native = (Currency)Enum.Parse(typeof(Currency), currency.ToString());
                player.AddCurrency(native, 3, true);
                check(player.SpendCurrency(native, 2), "FPS: sparse scope exercises spending in " + currency);
            }
            LedgerObserver.End(frame);
            var totals = plugin.Book.Snapshot().Single(value => value.Source.Id == machine.Guid);
            check(Enumerable.Range(0, 9).All(c => totals.EarnedAt(c) == 3m && totals.SpentAt(c) == 2m), "FPS: sparse scope records all nine currencies exactly");
            long batches = plugin.Book.BatchWrites;
            frame = LedgerObserver.Begin(element);
            check(frame.CurrencyMask == 0 && frame.Income.All(value => value == 0m) && frame.Spending.All(value => value == 0m), "FPS: reused scopes clear every previously touched currency slot");
            LedgerObserver.End(frame);
            check(plugin.Book.BatchWrites == batches, "FPS: a reused idle scope creates no stale currency record");
        }

        static void VerifyGuards(Collector collector, WorkspaceObject element, Action<bool, string> check)
        {
            var counter = new Harmony("fps.guard.constructors");
            counter.Patch(typeof(GameHookCall).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single(),
                prefix: new HarmonyMethod(typeof(FrameworkHotPathVerification), nameof(CountCall)));
            bool interested = false; int observed = 0; GameHookCall saved = null;
            var port = collector.Inputs[0];
            using (FoundationApi.GameHooks.SubscribeWhen("fps.guard", GameHookPoints.PortConsumed, () => interested,
                after: call => { observed++; saved = call; }))
            {
                try
                {
                    calls = 0;
                    for (int i = 0; i < 1000; i++) port.ConsumeItem();
                    check(calls == 0 && observed == 0, "FPS: 1000 uninterested port reads create no public invocation objects");
                    interested = true;
                    var item = new InventoryItem(new ItemType("fps_guard_item")); port.BufferedItems.Add(item);
                    port.ConsumeItem();
                    check(observed == 1 && saved.OriginalRan && ReferenceEquals(saved.Subject, element.Inputs[0])
                        && saved.Result<GameInventoryItem>().Type.Identifier == "fps_guard_item", "FPS: interested port reads retain exact subject and result metadata");
                    interested = false;
                    using (FoundationApi.GameHooks.Subscribe("fps.guard.coexist", GameHookPoints.PortConsumed, after: call => observed++))
                        port.ConsumeItem();
                    check(observed == 2, "FPS: a disabled interest guard preserves unrelated subscribers");
                    interested = true;
                    using (FoundationApi.GameHooks.SubscribeWhen("fps.guard.cancel", GameHookPoints.PortConsumed, () => true,
                        before: call => { call.SetResult<GameInventoryItem>(null); call.Cancel(); }, priority: 100))
                        port.ConsumeItem();
                    check(!saved.OriginalRan && saved.Result<GameInventoryItem>() == null, "FPS: no-argument hooks preserve cancellation and result overrides");
                }
                finally { counter.UnpatchSelf(); }
            }
        }

        static void VerifyFilteredScopes(Collector collector, WorkspaceObject element, Action<bool, string> check)
        {
            var counter = new Harmony("fps.filtered.frames");
            var frame = typeof(FoundationApi).Assembly.GetType("KingdomFoundation.Api.GameExecutionFrame");
            counter.Patch(AccessTools.Method(frame, "Rent"), prefix: new HarmonyMethod(typeof(FrameworkHotPathVerification), nameof(CountFrame)));
            bool interested = false; int began = 0, ended = 0;
            using (FoundationApi.ExecutionHooks.SubscribeActivity("fps.filtered", call => interested && ReferenceEquals(call.Subject, element),
                call => { began++; interested = false; return "state"; }, (call, state) => { if ((string)state == "state") ended++; }))
            {
                try
                {
                    frames = 0;
                    for (int i = 0; i < 1000; i++) collector.Update(.01f);
                    check(frames == 0 && began == 0 && ended == 0, "FPS: 1000 rejected activities rent no execution bookkeeping");
                    interested = true; collector.Update(.01f);
                    check(began == 1 && ended == 1 && frames == 1, "FPS: accepted activity completes once even if interest changes during begin");
                }
                finally { counter.UnpatchSelf(); }
            }
        }

        static void VerifyArmoryInterest(GamePlayer player, Action<bool, string> check)
        {
            foreach (var store in new Armory[] { new Armory(), new Pantry(), new Hoard(), new Treasury(), new Guildhouse() })
            {
                store.SetOutputType(null); player.Flows[0].Elements.Add(store);
                long observed = LedgerObserver.ObservedScopes;
                store.Update(.01f);
                check(LedgerObserver.ObservedScopes == observed, "FPS: idle native " + store.ElementType + " skips accounting scope capture");
                store.Inputs[0].BufferedItems.Add(new InventoryItem((ItemType)"iron_sword"));
                var cancellation = new Harmony("fps.armory.interest");
                cancellation.Patch(AccessTools.Method(typeof(Armory), "Update"), prefix: new HarmonyMethod(typeof(FrameworkHotPathVerification), nameof(SkipArmory)) { priority = Priority.Last });
                try
                {
                    store.Update(.01f);
                    check(LedgerObserver.ObservedScopes == observed + 1, "FPS: buffered native " + store.ElementType + " retains its currency accounting scope");
                }
                finally { cancellation.UnpatchSelf(); }
            }
        }

        static void VerifyPortFilters(Collector collector, WorkspaceObject element, Action<bool, string> check)
        {
            var counter = new Harmony("fps.port.filter.capture");
            counter.Patch(typeof(GameHookCall).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single(),
                prefix: new HarmonyMethod(typeof(FrameworkHotPathVerification), nameof(CountCall)));
            var item = new InventoryItem((ItemType)"iron_ore"); int matched = 0;
            using (FoundationApi.GameHooks.SubscribeFiltered("fps.port.filter", GameHookPoints.PortAcceptance, GameHookFilter.ForPortParent("Ledger"), before: call => matched++))
            {
                try
                {
                    calls = 0;
                    for (int i = 0; i < 1000; i++) collector.Inputs[0].CanAcceptItem(item);
                    check(calls == 0 && matched == 0, "FPS: 1000 unrelated port acceptance queries capture no invocation objects");
                    GameHookCall saved = null;
                    using (FoundationApi.GameHooks.SubscribeFiltered("fps.port.filter.match", GameHookPoints.PortAcceptance,
                        GameHookFilter.ForPortParent("Collector"), before: call => { saved = call; call.SetResult(false); call.Cancel(); }))
                    {
                        check(!collector.Inputs[0].CanAcceptItem(item) && saved.IsCancelled
                            && ReferenceEquals(saved.Subject, element.Inputs[0]) && saved.Argument<GameInventoryItem>(0).Type.Identifier == "iron_ore",
                            "FPS: matching typed port hooks preserve item arguments and cancelled results");
                    }
                    check(ReferenceEquals(element.Inputs[0].ParentIdentity, element), "FPS: lightweight parent access preserves exact building identity");
                }
                finally { counter.UnpatchSelf(); }
            }
        }
    }
}
