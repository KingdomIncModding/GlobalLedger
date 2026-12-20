using System;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using KingdomFoundation.Api;
using UnityEngine;

namespace KingdomGlobalLedger
{
    [BepInPlugin(Id, "Global Ledger", Version)]
    [BepInDependency("urakka.kingdominc.foundation", "0.14.11")]
    [BepInDependency("urakka.kingdominc.ledgermod", BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class GlobalLedgerPlugin : BaseUnityPlugin
    {
        void Awake()
        {
            Instance = this;
            try
            {
                Context = FoundationApi.ForMod(Id);
                EnableRollingAverage = Config.Bind("Averages", "EnableRollingAverage", false, "Smooth displayed rates over recent refresh samples. The selected observation window is independent.");
                RollingAverageEntries = Config.Bind("Averages", "RollingAverageEntries", 3, "Number of display refresh samples to average (2 to 30).");
                RegisterModConfig();
                RegisterResearch();
                LedgerObserver.Install(hooks);
                Locations.Install(hooks);
                hooks.Add(FoundationApi.GameHooks.Subscribe(Id, GameHookPoints.Cancel, before: LedgerCancelDismissPatch.Before, priority: 100));
                hooks.Add(FoundationApi.GameHooks.Subscribe(Id, GameHookPoints.UiVisibility, after: call => LedgerHudVisibilityPatch.Postfix(call.View)));
                hooks.Add(FoundationApi.GameHooks.Subscribe(Id, GameHookPoints.Escape, before: call =>
                {
                    if (!LedgerEscapeDismissPatch.Prefix(call.View))
                        call.Cancel();
                }));
                hooks.Add(FoundationApi.GameHooks.SubscribeFiltered(Id, GameHookPoints.ResearchCost, new GameHookFilter(subjectId: TechId), before: call =>
                {
                    call.SetResult(ResearchPrice());
                    call.Cancel();
                }));
                Navigation = gameObject.AddComponent<LedgerNavigation>();
                barElement = new LedgerBarElement(this) { IsVisible = Unlocked };
                barRegistration = Context.Register(barElement);
            }
            catch
            {
                Context?.Dispose();
                ReleaseHooks();
                Instance = null;
                throw;
            }
        }

        public const string Id = "urakka.kingdominc.globalledger", Version = "0.1.19";
        public const string TechId = "global_ledger", PrerequisiteTechId = "ledger_mod";
        internal static bool Unlocked => FoundationApi.World.IsInKingdom && FoundationApi.Progression.HasTech(TechId);
        internal static GlobalLedgerPlugin Instance;
        internal readonly LedgerBook Book = new LedgerBook(() => Time.realtimeSinceStartupAsDouble);
        internal readonly LedgerLocations Locations = new LedgerLocations();
        internal LedgerPanel Panel;
        internal LedgerNavigation Navigation;
        internal FoundationModContext Context;
        ITechNode research;
        LedgerBarElement barElement;
        IModBarRegistration barRegistration;
        bool lastUnlocked;
        int lastUnlockFrame = -1;
        static BepInEx.Logging.ManualLogSource fallbackLogger;
        internal static void LogWarningMessage(string message)
        {
            if (Instance != null)
            {
                Instance.Logger.LogWarning(message);
                return;
            }
            if (fallbackLogger == null)
                fallbackLogger = BepInEx.Logging.Logger.CreateLogSource("Global Ledger");
            fallbackLogger.LogWarning(message);
        }
        internal ConfigEntry<bool> EnableRollingAverage;
        internal ConfigEntry<int> RollingAverageEntries;
        System.Collections.Generic.List<IDisposable> hooks = new System.Collections.Generic.List<IDisposable>();
        GameKingdom player;
        void ReleaseHooks()
        {
            foreach (var hook in hooks)
                hook.Dispose();
            hooks.Clear();
        }

        internal void EnsurePlayer() => EnsurePlayer(FoundationApi.Kingdom);

        internal void EnsurePlayer(GameKingdom currentPlayer)
        {
            if (ReferenceEquals(player, currentPlayer))
            {
                if (lastUnlockFrame != Time.frameCount) SyncUnlockedState();
                return;
            }
            player = currentPlayer;
            Book.Reset();
            Locations.Reset();
            LedgerObserver.Reset();
            if (Navigation)
                Navigation.Clear();
            if (Panel)
            {
                Panel.ResetTree();
                if (Panel.gameObject.activeSelf)
                    Panel.ClosePopup();
            }
            SyncUnlockedState(true);
        }

        void SyncUnlockedState(bool force = false)
        {
            lastUnlockFrame = Time.frameCount;
            bool unlocked = Unlocked;
            if (!force && unlocked == lastUnlocked && barElement != null && barElement.IsVisible == unlocked)
                return;
            lastUnlocked = unlocked;
            if (barElement != null)
            {
                barElement.IsVisible = unlocked;
                barRegistration?.Refresh();
            }
            if (!unlocked && Panel && Panel.gameObject.activeSelf)
                Panel.ClosePopup(false);
        }

        void RegisterResearch()
        {
            var accountant = FoundationApi.ResearchAccess.Find("accountant") ?? throw new InvalidOperationException("Global Ledger requires native Accountant research.");
            var prerequisite = FoundationApi.ResearchAccess.Find(PrerequisiteTechId) ?? accountant;
            research = Context.Register(new TechNodeDefinition(
                TechId,
                "Global Ledger",
                Id,
                "Global Ledger",
                new Vector2(0, 180),
                "Kingdom-wide overview and source breakdown of currency earnings, operating expenses, and item production.",
                research: TechNodeOptions.Create(
                    nodeKind: "Utility",
                    costTier: accountant.CostTier,
                    costMultiplier: 0.5,
                    requirements: new[] { prerequisite.Identifier },
                    iconName: "Icons_149")));
            var native = FoundationApi.ResearchAccess.Find(research.Id);
            if (native != null)
            {
                native.SetCostCurrencies(accountant.CostCurrencies);
                native.ResetCost();
            }
            research.Clicked += _ => SyncUnlockedState(true);
        }

        internal static GameMoney ResearchPrice()
        {
            var price = new GameMoney();
            var accountant = FoundationApi.ResearchAccess.Find("accountant");
            if (accountant != null)
                foreach (var entry in accountant.GetCost().Entries)
                    price.Add(entry.CurrencyId, (long)Math.Ceiling(entry.Amount * 0.5));
            return price;
        }

        void OnDestroy()
        {
            Context?.Dispose();
            ReleaseHooks();
            LedgerObserver.Reset();
            if (Navigation)
                Destroy(Navigation);
            if (Instance == this)
                Instance = null;
        }

        void RegisterModConfig()
        {
            var section = Context.Settings("Global Ledger", "Tracks live currency earnings, operating expenses, and item production across your entire kingdom.");
            section.ClearElements();
            section.AddToggle(EnableRollingAverage, "Smoothing");
            section.AddText("Rates already average activity over the selected window. Smoothing blends additional display refreshes; it does not change that window.");
            section.AddSlider(RollingAverageEntries, 2, 30, "Refresh samples");
        }

        void Update() => EnsurePlayer();
    }
}
