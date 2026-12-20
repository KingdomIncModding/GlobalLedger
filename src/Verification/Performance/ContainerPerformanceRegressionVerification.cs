using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Assets.Source.Flow;
using Assets.Source.Flow.Elements;
using Assets.Source.Items;
using Assets.Source.Player;
using BalancedContainers;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using KingdomFoundation.Api;
using UnityEngine;

namespace KingdomGlobalLedger.Verification
{
    internal static class ContainerPerformanceRegressionVerification
    {
        internal static void Run(GlobalLedgerPlugin plugin, Action<bool, string> check)
        {
            var player = new GamePlayer();
            var flow = new FlowDiagram();
            player.Flows.Add(flow);
            GamePlayer.Current = player;
            plugin.EnsurePlayer();
            VerifyMembership(flow, check);
            VerifyTracking(flow, check);
            VerifyDiagnosticModes(check);
            VerifyHeaderGates(check);
        }

        static void VerifyMembership(FlowDiagram flow, Action<bool, string> check)
        {
            var deco = new FlowDeco { Position = Vector2Int.zero, Size = new Vector2Int(400, 400) };
            flow.Decorations.Add(deco);
            var container = FoundationApi.Kingdom.ActiveWorkspace.Decorations[0];
            int queries = 0;
            float now = 10f;
            var cache = new ContainerMembershipCache(_ => { queries++; return Array.Empty<WorkspaceObject>(); }, () => now);
            for (int i = 0; i < 1000; i++) cache.Read(container);
            check(queries == 1, "FPS: 1000 unchanged container reports reuse one membership query");
            deco.Position = new Vector2Int(10, -10);
            cache.Read(container);
            deco.Size = new Vector2Int(500, 500);
            cache.Read(container);
            check(queries == 3, "FPS: moving or resizing a container immediately refreshes its members");
            flow.Elements.Add(new Collector());
            cache.Read(container);
            check(queries == 4, "FPS: building count changes immediately refresh container members");
            cache.Invalidate();
            cache.Read(container);
            check(queries == 5, "FPS: workspace edit invalidation refreshes container members");
            now += 2.1f;
            cache.Read(container);
            check(queries == 6, "FPS: unannounced edits receive bounded membership reconciliation");
        }

        static void VerifyTracking(FlowDiagram flow, Action<bool, string> check)
        {
            var tracker = new ProductionRateTracker();
            var collector = flow.Elements[0];
            var routingIdentity = FoundationApi.Kingdom.ActiveWorkspace.Buildings[0];
            check(tracker.BeginBuildingActivity(routingIdentity) == null, "FPS: passive logistics skip container accounting capture");
            var valuation = new CountingValuationItem();
            var forge = new Forge();
            forge.Inputs.Clear();
            forge.Inputs.Add(new FlowInput(forge, 0));
            forge.Inputs[0].BufferedItems.Add(new InventoryItem(valuation));
            flow.Elements.Add(forge);
            var identity = FoundationApi.Kingdom.ActiveWorkspace.Buildings[1];
            valuation.Valuations = 0;
            var token = tracker.BeginBuildingActivity(identity);
            tracker.EndBuildingActivity(identity, token);
            check(valuation.Valuations == 0, "FPS: recipe-input observation does not calculate sale or mana prices");
            var shop = new Shop { MaxGold = 10000 };
            flow.Elements.Add(shop);
            var seller = FoundationApi.Kingdom.ActiveWorkspace.Buildings[2];
            token = tracker.BeginBuildingActivity(seller);
            shop.CollectedGold += 50;
            tracker.EndBuildingActivity(seller, token);
            token = tracker.BeginBuildingActivity(seller);
            shop.CollectedGold -= 50;
            tracker.OnCurrencyAdded(GameCurrency.Gold, 50);
            tracker.EndBuildingActivity(seller, token);
            var currencies = new Dictionary<GameCurrency, double>();
            tracker.AccumulateBuildingRates(seller, 10, new Dictionary<string, double>(), currencies);
            check(currencies.TryGetValue(GameCurrency.Gold, out var rate) && Math.Abs(rate - 50) < .001, "FPS: collection transfers do not double container currency production");
            var producer = new DevSpawner();
            flow.Elements.Add(producer);
            var producing = FoundationApi.Kingdom.ActiveWorkspace.Buildings[3];
            token = tracker.BeginBuildingActivity(producing);
            producer.Outputs[0].BufferedItems.Add(new InventoryItem(valuation));
            tracker.EndBuildingActivity(producing, token);
            var items = new Dictionary<string, double>();
            tracker.AccumulateBuildingRates(producing, 10, items, new Dictionary<GameCurrency, double>());
            check(items.TryGetValue(valuation.Identifier, out rate) && Math.Abs(rate - 1) < .001, "FPS: container tracker still records actual produced items");
        }

        static void VerifyDiagnosticModes(Action<bool, string> check)
        {
            foreach (var state in Enum.GetValues(typeof(ResourceDiagnosticState)).Cast<ResourceDiagnosticState>())
            {
                var summary = new ResourceProductionEntry(ContainerTargetKind.Item, "fps_status_item", "Fixture", null, false)
                    { CurrentPerSecond = state == ResourceDiagnosticState.Operational ? 10 : 1, PotentialPerSecond = 10 };
                var building = new BuildingProductionEntry("Fixture", null, 1, Vector2Int.zero, Vector2.one, ContainerTargetKind.Item, summary.Id, "Fixture", null, false)
                    { CurrentPerSecond = summary.CurrentPerSecond, PotentialPerSecond = 10 };
                var sample = new BuildingDiagnosticSample("Fixture", state == ResourceDiagnosticState.Operational,
                    state == ResourceDiagnosticState.Saturated || state == ResourceDiagnosticState.Oversaturated, false, false, false,
                    state == ResourceDiagnosticState.Starved, false, false, false, state == ResourceDiagnosticState.Idle,
                    state == ResourceDiagnosticState.Oversaturated ? 10 : 0, Array.Empty<string>(), Array.Empty<string>());
                var samples = new Dictionary<string, BuildingDiagnosticSample> { [ResourceStatusAnalyzer.MakeBuildingKey(Vector2Int.zero, "Fixture")] = sample };
                var light = ResourceStatusAnalyzer.AnalyzeAll(new[] { summary }, new[] { building }, samples, false, .95, false).Single();
                var detail = ResourceStatusAnalyzer.AnalyzeAll(new[] { summary }, new[] { building }, samples, false, .95, true).Single();
                check(light.State == detail.State && light.Headline.Length == 0 && detail.Headline.Length > 0,
                    "FPS: lightweight header preserves detailed diagnostic classification for " + state);
            }
        }

        static void VerifyHeaderGates(Action<bool, string> check)
        {
            var root = new GameObject("FPS header fixture", typeof(RectTransform), typeof(Canvas));
            root.SetActive(false);
            var canvas = root.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            var header = new GameObject("Header", typeof(RectTransform));
            var rect = header.GetComponent<RectTransform>();
            rect.SetParent(root.transform, false);
            rect.sizeDelta = new Vector2(120, 40);
            var overlay = header.AddComponent<ContainerHeaderOverlay>();
            AccessTools.Field(typeof(ContainerHeaderOverlay), "barRect").SetValue(overlay, rect);
            AccessTools.Field(typeof(ContainerHeaderOverlay), "worldCanvas").SetValue(overlay, canvas);
            try
            {
                rect.position = new Vector3(Screen.width / 2f, Screen.height / 2f, 0);
                var visibility = AccessTools.Method(typeof(ContainerHeaderOverlay), "HeaderInViewport");
                check((bool)visibility.Invoke(overlay, null), "FPS: on-screen header passes the report visibility gate");
                rect.position = new Vector3(Screen.width * 2f, Screen.height * 2f, 0);
                check(!(bool)visibility.Invoke(overlay, null), "FPS: off-screen header skips report calculations");
                var container = FoundationApi.Kingdom.ActiveWorkspace.Decorations[0];
                var config = new ContainerConfig(new ConfigFile(Path.Combine(Paths.GameRootPath, "fps-container-test.cfg"), false));
                config.ShowHeaderOnRegularContainers.Value = false;
                var snapshot = new ContainerProductionSnapshot(Array.Empty<ResourceProductionEntry>(), Array.Empty<BuildingProductionEntry>());
                AccessTools.Field(typeof(ContainerHeaderOverlay), "container").SetValue(overlay, container);
                AccessTools.Field(typeof(ContainerHeaderOverlay), "config").SetValue(overlay, config);
                AccessTools.Field(typeof(ContainerHeaderOverlay), "store").SetValue(overlay, new ContainerTargetStore());
                AccessTools.Field(typeof(ContainerHeaderOverlay), "calculator").SetValue(overlay, new ContainerProductionCalculator(new ProductionRateTracker()));
                AccessTools.Field(typeof(ContainerHeaderOverlay), "barRoot").SetValue(overlay, header);
                AccessTools.Field(typeof(ContainerHeaderOverlay), "lastSnapshot").SetValue(overlay, snapshot);
                AccessTools.Method(typeof(ContainerHeaderOverlay), "Update").Invoke(overlay, null);
                check(!header.activeSelf && ReferenceEquals(AccessTools.Field(typeof(ContainerHeaderOverlay), "lastSnapshot").GetValue(overlay), snapshot),
                    "FPS: disabled regular headers skip calculation before constructing a report");
            }
            finally { UnityEngine.Object.Destroy(root); }
        }
    }
}
