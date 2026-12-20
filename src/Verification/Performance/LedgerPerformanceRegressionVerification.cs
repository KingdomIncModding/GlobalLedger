using System;
using System.Collections.Generic;
using System.Linq;
using Assets.Source.Flow;
using Assets.Source.Flow.Elements;
using Assets.Source.Items;
using Assets.Source.Player;
using HarmonyLib;
using KingdomFoundation.Api;

namespace KingdomGlobalLedger.Verification
{
    internal static class LedgerPerformanceRegressionVerification
    {
        static int legacyObjects;
        static void CountLegacy() => legacyObjects++;
        static bool SkipOriginal() => false;

        internal static void Run(GlobalLedgerPlugin plugin, Action<bool, string> check)
        {
            VerifyActivityScopes(check);
            VerifyOutputRevisions(plugin, check);
        }

        static void VerifyActivityScopes(Action<bool, string> check)
        {
            var fixture = new ActivityScopeFixture();
            var method = AccessTools.Method(typeof(ActivityScopeFixture), nameof(ActivityScopeFixture.Update));
            var constructors = typeof(GameExecutionCall).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var counter = new Harmony("urakka.fps.verification.scope-count");
            counter.Patch(constructors.Single(), prefix: new HarmonyMethod(typeof(LedgerPerformanceRegressionVerification), nameof(CountLegacy)));
            GameActivityCall saved = default;
            int ended = 0;
            try
            {
                using (FoundationApi.ExecutionHooks.SubscribeActivityExternal("fps.scopes", method, call => { saved = call; return null; }, (call, state) => { saved = call; ended++; }))
                {
                    legacyObjects = 0;
                    for (int i = 0; i < 1000; i++) fixture.Update(.5f);
                    check(legacyObjects == 0 && ended == 1000 && saved.OriginalRan && saved.Delta == .5f && ReferenceEquals(saved.Subject, fixture),
                        "FPS: 1000 activity scopes retain metadata without creating legacy invocation objects");
                    var retained = saved;
                    fixture.Update(.25f);
                    check(retained.Delta == .5f, "FPS: retained value metadata is not changed by pooled bookkeeping");
                    var expected = new InvalidOperationException("Expected native activity failure");
                    fixture.Body = _ => throw expected;
                    try { fixture.Update(.1f); check(false, "Activity exception must propagate"); }
                    catch (InvalidOperationException error) { check(ReferenceEquals(error, expected) && ReferenceEquals(saved.Exception, error), "FPS: activity completion preserves the original exception"); }
                    fixture.Body = null;
                    var endOrder = new List<float>();
                    using (FoundationApi.ExecutionHooks.SubscribeActivityExternal("fps.nesting", method, _ => null, (call, _) => endOrder.Add(call.Delta)))
                    {
                        fixture.Body = delta => { if (delta > 0) fixture.Update(delta - 1); };
                        fixture.Update(2);
                        check(endOrder.SequenceEqual(new[] { 0f, 1f, 2f }), "FPS: nested activity scopes complete in stack order");
                        fixture.Body = null;
                    }
                    GameExecutionCall legacy = null;
                    using (FoundationApi.ExecutionHooks.SubscribeExternal("fps.legacy", method, call => { legacy = call; return null; }, (_, __) => { }))
                    {
                        fixture.Update(.75f);
                        check(legacy.Argument<float>(0) == .75f && legacy.OriginalRan, "FPS: legacy and value observers coexist with original argument values");
                        var previous = legacy;
                        fixture.Update(.2f);
                        check(previous.Argument<float>(0) == .75f && !ReferenceEquals(previous, legacy), "FPS: retained legacy invocation objects are never recycled");
                    }
                    var cancellation = new Harmony("urakka.fps.verification.cancel");
                    cancellation.Patch(method, prefix: new HarmonyMethod(typeof(LedgerPerformanceRegressionVerification), nameof(SkipOriginal)) { priority = Priority.Last });
                    try
                    {
                        int before = fixture.Calls;
                        fixture.Update(.4f);
                        check(fixture.Calls == before && !saved.OriginalRan, "FPS: cancelled native calls still finish their activity scope");
                    }
                    finally { cancellation.UnpatchSelf(); }
                }
                IDisposable disposed = null;
                int completed = 0;
                disposed = FoundationApi.ExecutionHooks.SubscribeActivityExternal("fps.dispose", method, _ => { disposed.Dispose(); return null; }, (_, __) => completed++);
                fixture.Update(.1f);
                fixture.Update(.1f);
                check(completed == 1, "FPS: disposing during begin finishes that scope and prevents later scopes");
            }
            finally { counter.UnpatchSelf(); }
        }

        static void VerifyOutputRevisions(GlobalLedgerPlugin plugin, Action<bool, string> check)
        {
            var player = new GamePlayer();
            var flow = new FlowDiagram();
            player.Flows.Add(flow);
            GamePlayer.Current = player;
            plugin.EnsurePlayer();
            var item = new ItemType("fps_revision_item");
            var spawner = new DevSpawner { Item = item };
            flow.Elements.Add(spawner);
            spawner.Outputs[0].BufferedItems.Add(new InventoryItem(item));
            var identity = FoundationApi.Kingdom.ActiveWorkspace.Buildings[0];
            var port = identity.Outputs[0];
            long revision = port.BufferRevision;
            var cache = LedgerObservationPlan.For(identity).OutputCache;
            cache.Read(identity);
            for (int i = 0; i < 1000; i++) spawner.Update(.01f);
            check(cache.Captures == 1 && plugin.Book.Snapshot().Count == 0, "FPS: 1000 unchanged output updates reuse one exact inventory capture");
            spawner.Outputs[0].BufferedItems[0] = new InventoryItem(item);
            check(port.BufferRevision > revision && cache.Changed(identity), "FPS: same-count item replacement invalidates the output capture");
            cache.Read(identity);
            revision = port.BufferRevision;
            spawner.Outputs[0].BufferedItems = new List<InventoryItem>(spawner.Outputs[0].BufferedItems);
            check(port.BufferRevision > revision && cache.Changed(identity), "FPS: replacing the buffer list invalidates the output capture");
            var frame = LedgerObserver.Begin(identity);
            spawner.Outputs[0].BufferedItems[0] = new InventoryItem(item);
            LedgerObserver.End(frame);
            check(plugin.Book.Snapshot().Single().ItemProduced(item.Identifier) == 1, "FPS: output replacement inside an operation counts the new item exactly once");
            var previousPort = spawner.Outputs[0];
            spawner.Outputs[0] = new FlowOutput(spawner, 0);
            check(cache.Changed(identity), "FPS: replacing an output port invalidates the cached layout");
            spawner.Outputs[0] = previousPort;
            spawner.Outputs.Add(new FlowOutput(spawner, 1));
            check(cache.Changed(identity), "FPS: adding output ports invalidates the cached layout");
        }
    }
}
