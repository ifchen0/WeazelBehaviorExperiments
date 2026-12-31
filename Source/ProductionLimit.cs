using System.Collections.Generic;
using System.Linq;
using FuPoSpa;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace WeazelBehaviorExperiments
{
    // Replaces the spawner of the essence refiner and the G.A.M. incubator (Patches/ProductionLimit.xml).
    public class CompProperties_LimitedSpawner : CompProperties_FuelPoweredSpawner
    {
        // Stock limit of new buildings, and of those in saves from before the limit existed.
        public int defaultLimit;

        public CompProperties_LimitedSpawner()
        {
            compClass = typeof(CompLimitedSpawner);
        }

        public override void ResolveReferences(ThingDef parentDef)
        {
            base.ResolveReferences(parentDef);
            // The original drops the whole batch when this many products lie next to the building.
            spawnMaxAdjacent = -1;
            // CompLimitedSpawner uses up the essence itself.
            CompProperties_Refuelable fuel = parentDef.GetCompProperties<CompProperties_Refuelable>();
            if (fuel != null) fuel.externalTicking = true;
        }
    }

    // Two changes to the original spawner:
    // - essence is only used up while the countdown runs, so a power cut or a blocked output wastes none;
    // - a stock limit stops colonists from refilling the building. Loaded essence is still used.
    public class CompLimitedSpawner : CompFuelPoweredSpawner
    {
        private const int BlockedCheckInterval = 60;
        private const int MaxLimit = 2000;
        private const int LimitStep = 25;

        private static readonly AccessTools.FieldRef<CompFuelPoweredSpawner, int> TicksUntilSpawn =
            AccessTools.FieldRefAccess<CompFuelPoweredSpawner, int>("ticksUntilSpawn");

        // Products in storage at which refilling stops. 0 means no limit.
        public int limit;
        private bool blocked;
        private CompRefuelable fuel;

        private ThingDef Product => Props.thingToSpawn;
        // Same count as a "do until you have X" bill: storage only.
        private int Stock => parent.Map.resourceCounter.GetCount(Product);
        public bool LimitReached => limit > 0 && parent.Spawned && Stock >= limit;

        private int DefaultLimit => ((CompProperties_LimitedSpawner)props).defaultLimit;

        public override void Initialize(CompProperties props)
        {
            base.Initialize(props);
            limit = DefaultLimit;
        }

        public override void PostSpawnSetup(bool respawningAfterLoad)
        {
            base.PostSpawnSetup(respawningAfterLoad);
            fuel = parent.GetComp<CompRefuelable>();
        }

        public override void CompTick()
        {
            if (!parent.Spawned) return;
            int before = TicksUntilSpawn(this);
            // Last tick of the batch: the original would restart the countdown even if nothing could be placed.
            if (before <= 1)
            {
                if (blocked && !parent.IsHashIntervalTick(BlockedCheckInterval)) return;
                blocked = !TryFindSpawnCell(parent, Product, Props.spawnCount, out _);
                if (blocked) return;
            }
            base.CompTick();
            if (TicksUntilSpawn(this) != before)
                fuel?.ConsumeFuel(fuel.Props.fuelConsumptionRate / GenDate.TicksPerDay);
        }

        public override void PostExposeData()
        {
            base.PostExposeData();
            Scribe_Values.Look(ref limit, "WBE_productionLimit", DefaultLimit);
        }

        public override IEnumerable<Gizmo> CompGetGizmosExtra()
        {
            foreach (Gizmo g in base.CompGetGizmosExtra()) yield return g;
            if (parent.Faction != Faction.OfPlayer) yield break;
            yield return new Command_ProductionLimit
            {
                defaultLabel = "WBE_ProductionLimit".Translate(),
                defaultDesc = "WBE_ProductionLimit_Desc".Translate(Product.label),
                icon = Product.uiIcon,
                defaultIconColor = Product.uiIconColor,
                action = OpenLimitDialog,
            };
        }

        // Applies to every selected building of the same kind.
        private void OpenLimitDialog()
        {
            List<CompLimitedSpawner> targets = Find.Selector.SelectedObjects.OfType<ThingWithComps>()
                .Where(t => t.def == parent.def && t.Faction == Faction.OfPlayer)
                .Select(t => t.GetComp<CompLimitedSpawner>()).ToList();
            Find.WindowStack.Add(new Dialog_Slider(
                x => x == 0 ? "WBE_ProductionLimit_None".Translate() : "WBE_ProductionLimit_Value".Translate(Product.label, x),
                0, MaxLimit, x => targets.ForEach(t => t.limit = x), limit, LimitStep));
        }

        public override string CompInspectStringExtra()
        {
            string text = base.CompInspectStringExtra();
            if (!parent.Spawned) return text;
            if (blocked) text = Append(text, "WBE_ProductionBlocked".Translate());
            if (limit > 0)
                text = Append(text, (LimitReached ? "WBE_ProductionLimit_Reached" : "WBE_ProductionLimit_Status").Translate(Stock, limit));
            return text;
        }

        private static string Append(string text, string line) => text.NullOrEmpty() ? line : text + "\n" + line;
    }

    public class Command_ProductionLimit : Command_Action
    {
        // One click with several buildings selected opens one dialog, not one per building.
        public override bool InheritInteractionsFrom(Gizmo other) => false;
    }

    // Ordering a refill by hand (forced) still works.
    [HarmonyPatch(typeof(RefuelWorkGiverUtility), nameof(RefuelWorkGiverUtility.CanRefuel))]
    public static class Patch_CanRefuel
    {
        public static bool Prefix(Thing t, bool forced, ref bool __result)
        {
            if (forced || !ProductionLimit.Reached(t)) return true;
            __result = false;
            return false;
        }
    }

    // For mods with their own refuelling jobs, which ask this instead (Hauler's Dream).
    [HarmonyPatch(typeof(CompRefuelable), nameof(CompRefuelable.ShouldAutoRefuelNow), MethodType.Getter)]
    public static class Patch_ShouldAutoRefuelNow
    {
        public static void Postfix(CompRefuelable __instance, ref bool __result)
        {
            if (__result && ProductionLimit.Reached(__instance.parent)) __result = false;
        }
    }

    public static class ProductionLimit
    {
        public static bool Reached(Thing t) => t.TryGetComp<CompLimitedSpawner>()?.LimitReached ?? false;
    }
}
