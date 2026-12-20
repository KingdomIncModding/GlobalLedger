using System;
using System.Diagnostics;
using Assets.Source.Flow;
using Assets.Source.Flow.Elements;
using Assets.Source.Items;
using Assets.Source.Player;
using LightJson;
using HarmonyLib;
using KingdomFoundation.Api;
using Assets.Behaviour.UI;

namespace KingdomGlobalLedger.Verification
{
    internal static class LedgerPerformanceVerification
    {
        static int raycastQueries;
        static void CountRaycast() => raycastQueries++;
        internal static void Run(GlobalLedgerPlugin plugin, JsonObject result, Action<bool, string> check)
        {
            var timings = new JsonObject();
            var item = new ItemType("fps_verification_item");
            var blocked = World(plugin);
            for (int i = 0; i < 250; i++)
            {
                var spawner = new DevSpawner { Item = item };
                spawner.Outputs[0].BufferSize = 16;
                for (int j = 0; j < 16; j++) spawner.Outputs[0].BufferedItems.Add(new InventoryItem(item));
                blocked.Elements.Add(spawner);
            }
            timings["blocked250Buffers16"] = Measure(blocked, 120);
            check(plugin.Book.Snapshot().Count == 0, "FPS: blocked producers do not fabricate production");
            var routing = World(plugin);
            for (int i = 0; i < 1000; i++) routing.Elements.Add(new Collector());
            timings["idle1000Collectors"] = Measure(routing, 120);
            check(plugin.Book.Snapshot().Count == 0, "FPS: routing-only updates do not fabricate production");
            timings["pointerQueries100OneFrame"] = MeasurePointerQueries();
            result["fpsBenchmarks"] = timings;
        }

        static FlowDiagram World(GlobalLedgerPlugin plugin)
        {
            var player = new GamePlayer();
            var flow = new FlowDiagram();
            player.Flows.Add(flow);
            GamePlayer.Current = player;
            plugin.EnsurePlayer();
            return flow;
        }

        static JsonObject Measure(FlowDiagram flow, int frames)
        {
            for (int i = 0; i < 10; i++) flow.Update(1f / 60f);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long probe = GC.GetAllocatedBytesForCurrentThread();
            GC.KeepAlive(new byte[4096]);
            bool allocationCounterAvailable = GC.GetAllocatedBytesForCurrentThread() > probe;
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < frames; i++) flow.Update(1f / 60f);
            timer.Stop();
            var result = new JsonObject
            {
                ["buildings"] = flow.Elements.Count,
                ["iterations"] = frames,
                ["millisecondsPerIteration"] = timer.Elapsed.TotalMilliseconds / frames,
                ["allocationCounterAvailable"] = allocationCounterAvailable
            };
            if (allocationCounterAvailable) result["allocatedBytesPerIteration"] = (double)(GC.GetAllocatedBytesForCurrentThread() - bytes) / frames;
            return result;
        }

        static JsonObject MeasurePointerQueries()
        {
            if (UnityEngine.EventSystems.EventSystem.current == null) throw new InvalidOperationException("Pointer benchmark requires the native EventSystem.");
            var hooks = new Harmony("urakka.fps.verification.raycast-count");
            hooks.Patch(AccessTools.Method(typeof(UIHelper), nameof(UIHelper.GetAllMouseOverUI)),
                prefix: new HarmonyMethod(typeof(LedgerPerformanceVerification), nameof(CountRaycast)));
            try
            {
                var ui = FoundationApi.UiAccess;
                GC.KeepAlive(ui.IsPointerOverNonWorkspaceUi);
                AccessTools.Field(ui.GetType(), "pointerFrame")?.SetValue(ui, -1);
                raycastQueries = 0;
                bool value = false;
                var timer = Stopwatch.StartNew();
                for (int i = 0; i < 100; i++) value |= ui.IsPointerOverNonWorkspaceUi;
                timer.Stop();
                return new JsonObject { ["queries"] = 100, ["fullRaycasts"] = raycastQueries, ["milliseconds"] = timer.Elapsed.TotalMilliseconds, ["result"] = value };
            }
            finally { hooks.UnpatchSelf(); }
        }
    }
}
