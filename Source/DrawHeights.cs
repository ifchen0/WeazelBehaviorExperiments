using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using AlienRace;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace WeazelBehaviorExperiments
{
    // Weazel Mode sorts its clothes, ears and tail with height offsets of up to 1.6, but the next altitude layer is only
    // 0.366 above the pawn. With a mod that draws trees over pawns, those parts end up above the canopy.
    // This squeezes the offsets once at startup so they stay within the pawn's own layer, in the same order.
    [StaticConstructorOnStartup]
    public static class DrawHeights
    {
        // Offsets below this are fine and left alone. 0.3 is what Alien Races gives every addon in front of the body.
        private const float FromMin = 0.29f, FromMax = 1.6f;
        // Target heights, draw layer included. Vanilla spreads a pawn over 0 to 0.037 and moves each pawn up or down by
        // up to 0.037 on top; Pawn Depth Order moves pawns in a crowd by much more, one 0.08 step per pawn. Staying
        // just above the vanilla parts keeps a Weazel about as tall as any other pawn, so that it behaves like one.
        private const float ToMin = 0.042f, ToMax = 0.08f;

        // Vanilla's base layers for worn apparel (render tree nodes ApparelHead and ApparelBody).
        private const float HeadLayer = 70f, BodyLayer = 20f;

        // HAR's own height for body addons, before layerOffset.
        private const float AddonBase = 0.3f;

        static DrawHeights()
        {
            foreach (ThingDef def in DefDatabase<ThingDef>.AllDefs.Where(d =>
                d.modContentPack != null && d.modContentPack.PackageIdPlayerFacing.EqualsIgnoreCase(HelmetHair.WeazelModeId)))
            {
                if (def.apparel?.drawData != null) FixDrawData(def.apparel.drawData, IsHeadgear(def.apparel) ? HeadLayer : BodyLayer);
                if (def is ThingDef_AlienRace race) FixAddons(race);
            }
        }

        // The height the part's own layer adds is taken off, or helmets would end up above armour.
        private static float Squeeze(float y, float layer) =>
            y < FromMin ? y : Mathf.Lerp(ToMin, ToMax, Mathf.InverseLerp(FromMin, FromMax, y)) - PawnRenderUtility.AltitudeForLayer(layer);

        // Same choice as vanilla's DynamicPawnRenderNodeSetup_Apparel.
        private static bool IsHeadgear(ApparelProperties apparel)
        {
            if (apparel.parentTagDef == PawnRenderNodeTagDefOf.ApparelHead) return true;
            if (apparel.parentTagDef == PawnRenderNodeTagDefOf.ApparelBody) return false;
            return apparel.LastLayer == ApparelLayerDefOf.Overhead || apparel.LastLayer == ApparelLayerDefOf.EyeCover;
        }

        private static void FixDrawData(DrawData data, float layer)
        {
            foreach (string name in new[] { "defaultData", "dataNorth", "dataEast", "dataSouth", "dataWest" })
            {
                FieldInfo field = AccessTools.Field(typeof(DrawData), name);
                // An unset facing (null) does not match and keeps falling back to the default.
                if (!(field.GetValue(data) is DrawData.RotationalData facing) || !facing.offset.HasValue) continue;
                Vector3 offset = facing.offset.Value;
                offset.y = Squeeze(offset.y, layer);
                facing.offset = offset;
                field.SetValue(data, facing);
            }
        }

        private static void FixAddons(ThingDef_AlienRace race)
        {
            var done = new HashSet<AlienPartGenerator.RotationOffset>();
            foreach (AlienPartGenerator.BodyAddon addon in race.alienRace.generalSettings.alienPartGenerator.bodyAddons)
                foreach (AlienPartGenerator.DirectionalOffset offsets in new[] { addon.offsets, addon.femaleOffsets })
                {
                    if (offsets == null) continue;
                    FixAddon(addon, offsets.south, false, done);
                    FixAddon(addon, offsets.east, false, done);
                    FixAddon(addon, offsets.west, false, done);
                    FixAddon(addon, offsets.north, addon.layerInvert, done);
                }
        }

        // HAR draws an addon at 0.3 + layerOffset, negated when it is behind the body and again when inverted.
        private static void FixAddon(AlienPartGenerator.BodyAddon addon, AlienPartGenerator.RotationOffset facing, bool inverted,
            HashSet<AlienPartGenerator.RotationOffset> done)
        {
            if (facing == null || !done.Add(facing)) return;
            float sign = addon.inFrontOfBody != inverted ? 1f : -1f;
            float y = sign * (AddonBase + facing.layerOffset);
            float squeezed = Squeeze(y, 0f);
            if (squeezed != y) facing.layerOffset = sign * squeezed - AddonBase;
        }
    }
}
