using BepInEx.Logging;
using KingdomFoundation.Api;
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace KingdomGlobalLedger
{
    internal static class LedgerObserver
    {
        sealed class ErrorThrottleState
        {
            internal double LastLoggedTime;
            internal int SuppressedCount;
        }

        const double ErrorLogCooldownSeconds = 10.0;
        const int MaxErrorKeys = 64;
        static readonly Dictionary<string, ErrorThrottleState> errorThrottles = new Dictionary<string, ErrorThrottleState>(StringComparer.Ordinal);
        internal static int WarningLogsEmitted { get; private set; }
        internal static int WarningLogsSuppressed { get; private set; }

        internal static void AddCount(Dictionary<string, decimal> map, string key, decimal delta)
        {
            if (string.IsNullOrEmpty(key) || key == "dummy_passthrough")
                return;
            map.TryGetValue(key, out var existing);
            map[key] = LedgerMath.AddSaturated(existing, delta);
        }

        internal static long ObservedScopes, SkippedScopes, RecordedBatches;
        internal static LedgerFrame Begin(WorkspaceObject element)
        {
            var kingdom = FoundationApi.Kingdom;
            GlobalLedgerPlugin.Instance?.EnsurePlayer(kingdom);
            if (element == null || kingdom == null || current?.Element == element)
                return null;
            var plan = LedgerObservationPlan.For(element);
            if (plan.Passive || (element.Production.IsRecipe && !element.Production.HasRecipe))
            {
                SkippedScopes++;
                return null;
            }
            ObservedScopes++;
            var frame = pool.Count > 0 ? pool.Pop() : new LedgerFrame();
            frame.Element = element;
            frame.Plan = plan;
            frame.CaptureOutputs = plan.CaptureOutputs(element);
            frame.CustomNode = element.Behaviour != null;
            frame.Parent = current;
            frame.Player = kingdom;
            frame.ResetCurrency();
            frame.OutputsBefore = null;
            frame.VisitorsBefore.Clear();
            frame.ConsumedCandidates.Clear();
            frame.Produced.Clear();
            frame.Consumed.Clear();
            if (plan.Till)
                ReadTray(element, frame.Tray);
            SnapshotItemsBefore(element, frame);
            current = frame;
            return frame;
        }

        internal static LedgerFrame current;
        static readonly Stack<LedgerFrame> pool = new Stack<LedgerFrame>();
        internal static LedgerBookSource Describe(WorkspaceObject element)
        {
            return LedgerSourceCache.Describe(element);
        }

        // Balance in till + wallet income makes collecting a transfer, never a second sale.
        internal static void End(LedgerFrame frame)
        {
            if (frame == null || current != frame)
                return;
            current = frame.Parent;
            try
            {
                if (frame.Player != FoundationApi.Kingdom || GlobalLedgerPlugin.Instance == null)
                    return;
                if (frame.Plan.Till)
                {
                    frame.AddIncome(0, frame.Element.Production.CollectedCurrency(GameCurrency.Gold) - frame.Tray[0]);
                    frame.AddIncome(1, frame.Element.Production.CollectedCurrency(GameCurrency.Requisition) - frame.Tray[1]);
                    frame.AddIncome(4, frame.Element.Production.CollectedCurrency(GameCurrency.Mana) - frame.Tray[4]);
                    frame.AddIncome(5, frame.Element.Production.CollectedCurrency(GameCurrency.Crown) - frame.Tray[5]);
                }
                SnapshotItemsAfter(frame.Element, frame);
                if (GlobalLedgerPlugin.Instance.Book.RecordBatch(frame))
                    RecordedBatches++;
            }
            finally
            {
                frame.Element = null;
                frame.Parent = null;
                frame.Player = null;
                frame.Plan = null;
                frame.CustomNode = false;
                frame.OutputsBefore = null;
                frame.VisitorsBefore.Clear();
                frame.ConsumedCandidates.Clear();
                frame.RemainingVisitors.Clear();
                frame.Produced.Clear();
                frame.Consumed.Clear();
                pool.Push(frame);
            }
        }

        static void Enter(WorkspaceObject __instance, out LedgerFrame __state) => __state = Begin(__instance);
        static bool IsObservedActivity(GameActivityCall call)
        {
            if (call.Subject is WorkspaceObject element && !LedgerObservationPlan.IsPassiveType(element.TypeId))
            {
                // Native armory-family stores spend currency only while accepting buffered input.
                // Their output withdrawals are transfers, already excluded from item production.
                var production = element.Production;
                if (call.Operation != "Update" || !production.IsArmory
                    || production.InputCount > 0 && production.BufferedInputCount(0) > 0) return true;
            }
            SkippedScopes++;
            return false;
        }
        internal static void Install(List<IDisposable> hooks)
        {
            hooks.Add(FoundationApi.ExecutionHooks.SubscribeActivity(GlobalLedgerPlugin.Id,
                IsObservedActivity,
                call => Begin((WorkspaceObject)call.Subject), (call, state) => Leave(state as LedgerFrame, call.Exception)));
            hooks.Add(FoundationApi.GameHooks.Subscribe(GlobalLedgerPlugin.Id, GameHookPoints.CurrencyAdded, after: call => LedgerIncomePatch.Postfix((GameKingdom)call.Subject, call.Argument<GameCurrency>(0), call.Argument<long>(1), call.Argument<bool>(2))));
            hooks.Add(FoundationApi.GameHooks.SubscribeWhen(GlobalLedgerPlugin.Id, GameHookPoints.CurrencySpent, () => current != null, after: call => LedgerSpendingPatch.Postfix((GameKingdom)call.Subject, call.Argument<GameCurrency>(0), call.Argument<long>(1), call.Result<bool>())));
            hooks.Add(FoundationApi.GameHooks.SubscribeWhen(GlobalLedgerPlugin.Id, GameHookPoints.PortConsumed, () => current != null, after: call => LedgerConsumedPatch.Postfix((WorkspacePort)call.Subject, call.Result<GameInventoryItem>())));
            hooks.Add(FoundationApi.ExecutionHooks.Subscribe(GlobalLedgerPlugin.Id, GameExecutionPoints.WarUpdate, call =>
            {
                LedgerWarProgressPatch.Prefix((GameWarProgress)call.Subject);
                return null;
            }, (call, state) =>
            {
                try
                {
                    if (call.Exception == null)
                        LedgerWarProgressPatch.Postfix((GameWarProgress)call.Subject);
                }
                finally
                {
                    LedgerWarProgressPatch.Finalizer(call.Exception);
                }
            }));
            LedgerCustomNodeHooks.Install(hooks);
        }

        internal static Exception Leave(LedgerFrame __state, Exception __exception)
        {
            try
            {
                End(__state);
            }
            catch (Exception error)
            {
                ReportObserverError(__state?.Element, error);
            }

            return __exception;
        }

        static void ReportObserverError(WorkspaceObject element, Exception error)
        {
            string typeId = element?.TypeId ?? "unknown";
            string guid = element?.Guid ?? "none";
            string key = error.GetType().FullName + "|" + typeId;
            double now = Time.realtimeSinceStartupAsDouble;
            if (!errorThrottles.TryGetValue(key, out var state))
            {
                if (errorThrottles.Count >= MaxErrorKeys)
                    errorThrottles.Clear();
                errorThrottles[key] = state = new ErrorThrottleState { LastLoggedTime = double.NegativeInfinity };
            }
            if (now - state.LastLoggedTime < ErrorLogCooldownSeconds)
            {
                state.SuppressedCount++;
                WarningLogsSuppressed++;
                return;
            }
            int suppressed = state.SuppressedCount;
            state.SuppressedCount = 0;
            state.LastLoggedTime = now;
            WarningLogsEmitted++;
            string suffix = suppressed > 0 ? " (suppressed " + suppressed + " repeated errors)" : "";
            GlobalLedgerPlugin.LogWarningMessage("Accounting error for " + typeId + " [" + guid + "] at batch " + RecordedBatches + suffix + ": " + error);
        }

        static void ReadTray(WorkspaceObject element, decimal[] tray)
        {
            tray[0] = element.Production.CollectedCurrency(GameCurrency.Gold);
            tray[1] = element.Production.CollectedCurrency(GameCurrency.Requisition);
            tray[4] = element.Production.CollectedCurrency(GameCurrency.Mana);
            tray[5] = element.Production.CollectedCurrency(GameCurrency.Crown);
        }

        static void RecordNewOutputs(WorkspaceObject element, LedgerFrame frame, int startOutput, HashSet<GameInventoryItem> passthrough)
        {
            if (element.Outputs == null)
                return;
            for (int i = startOutput; i < element.Outputs.Count; i++)
            {
                var buffered = element.Outputs[i].BufferedItems;
                for (int j = 0; j < buffered.Count; j++)
                {
                    var item = buffered[j];
                    if (item?.Type != null && !frame.OutputsBefore.Contains(item)
                        && (passthrough == null || !passthrough.Contains(item))
                        && item.Type.Identifier != "dummy_passthrough")
                        AddCount(frame.Produced, item.Type.Identifier, 1);
                }
            }
        }

        internal static void Reset()
        {
            current = null;
            pool.Clear();
            errorThrottles.Clear();
            WarningLogsEmitted = 0;
            WarningLogsSuppressed = 0;
            LedgerObservationPlan.Reset();
            LedgerSourceCache.Reset();
            ObservedScopes = SkippedScopes = RecordedBatches = 0;
        }

        static void SnapshotItemsAfter(WorkspaceObject element, LedgerFrame frame)
        {
            if (frame.VisitorsBefore.Count > 0)
            {
                var remaining = frame.RemainingVisitors;
                remaining.Clear();
                foreach (var visitor in element.Production.Visitors)
                    remaining.Add(visitor);
                int visitorOutputs = element.TypeId == "Arena" ? Math.Min(2, element.Outputs.Count) : Math.Min(1, element.Outputs.Count);
                for (int i = 0; i < visitorOutputs; i++)
                {
                    var buffered = element.Outputs[i].BufferedItems;
                    for (int j = 0; j < buffered.Count; j++)
                        if (buffered[j] != null && !frame.OutputsBefore.Contains(buffered[j]))
                            remaining.Add(buffered[j]);
                }

                foreach (var(visitor, beforeType)in frame.VisitorsBefore)
                {
                    if (remaining.Contains(visitor))
                    {
                        if (visitor.Type != null && beforeType != null && visitor.Type != beforeType)
                        {
                            AddCount(frame.Consumed, beforeType.Identifier, 1);
                            AddCount(frame.Produced, visitor.Type.Identifier, 1);
                        }
                    }
                    else if (beforeType != null)
                        AddCount(frame.Consumed, beforeType.Identifier, 1);
                }
            }

            HashSet<GameInventoryItem> passthrough = null;
            if (frame.ConsumedCandidates.Count > 0)
            {
                var outputsNow = frame.RemainingVisitors;
                outputsNow.Clear();
                if (element.Outputs != null)
                {
                    for (int i = 0; i < element.Outputs.Count; i++)
                    {
                        var buffered = element.Outputs[i].BufferedItems;
                        for (int j = 0; j < buffered.Count; j++)
                            if (buffered[j] != null) outputsNow.Add(buffered[j]);
                    }
                }
                for (int i = 0; i < frame.ConsumedCandidates.Count; i++)
                {
                    var consumedItem = frame.ConsumedCandidates[i];
                    if (outputsNow.Contains(consumedItem) && !frame.OutputsBefore.Contains(consumedItem))
                    {
                        if (passthrough == null) passthrough = new HashSet<GameInventoryItem>();
                        passthrough.Add(consumedItem);
                    }
                    else if (consumedItem?.Type != null)
                    {
                        AddCount(frame.Consumed, consumedItem.Type.Identifier, 1);
                    }
                }
            }

            if (frame.CaptureOutputs && frame.Plan.OutputCache.Changed(element))
                RecordNewOutputs(element, frame, element.TypeId == "QuestBoard" ? 1 : 0, passthrough);
        }

        static void SnapshotItemsBefore(WorkspaceObject element, LedgerFrame frame)
        {
            if (frame.CaptureOutputs || frame.Plan.Visitors)
                frame.OutputsBefore = frame.Plan.OutputCache.Read(element);
            if (frame.Plan.Visitors)
                foreach (var item in element.Production.Visitors)
                    if (element.TypeId != "Arena" || item.Type?.IsHuman == true)
                        frame.VisitorsBefore.Add((item, item.Type));
        }
    }
}
