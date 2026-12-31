using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace WeazelBehaviorExperiments
{
    // Weazel Mode's helmets only hide the ears, so the whole hairstyle sticks out around them. With this on, only the
    // hair below the helmet is drawn, squeezed to the helmet's width where it comes out.
    // The trimmed picture is baked once per hairstyle + helmet from Weazel Mode's own textures, on first use. After that
    // nothing runs per frame: the draw tree asks for the hair material only when it rebuilds its draw requests.
    // One bake takes about 15 ms, so on a map they are spread out, one per frame, and pawns keep their full hair until
    // theirs is ready. A raid would otherwise freeze the game for a second or more.
    [StaticConstructorOnStartup]
    public static class HelmetHair
    {
        public const string WeazelModeId = "wherewolf.weazelracemod";

        // What to draw instead of the hair node's own materials while the helmet is drawn. Indexed by Rot4.
        private class Trim
        {
            public PawnRenderNode helmet;
            public readonly Material[] original = new Material[4];
            public readonly Material[] trimmed = new Material[4];
        }

        private static readonly HashSet<ThingDef> helmets;
        // Read from the parallel pre-draw phase, written on the main thread only.
        private static readonly ConditionalWeakTable<PawnRenderNode, Trim> trims = new ConditionalWeakTable<PawnRenderNode, Trim>();
        private static readonly Dictionary<BakeKey, Texture2D> baked = new Dictionary<BakeKey, Texture2D>();
        private static readonly Queue<BakeKey> bakeQueue = new Queue<BakeKey>();
        private static readonly HashSet<BakeKey> queued = new HashSet<BakeKey>();
        // Pawns with pictures in the queue, with the last one each of them needs.
        private static readonly Dictionary<Pawn, BakeKey> waiting = new Dictionary<Pawn, BakeKey>();
        private static int lastBakeFrame = -1;
        private static readonly Dictionary<(Material, Texture), Material> materials = new Dictionary<(Material, Texture), Material>();

        static HelmetHair()
        {
            helmets = new HashSet<ThingDef>(DefDatabase<ThingDef>.AllDefs.Where(IsEarsOnlyHelmet));
        }

        // Weazel Mode's helmets hide the ears only (hats list no flags). Read from the defs rather than a name list, so
        // new helmets are covered and one that starts hiding hair is left alone.
        private static bool IsEarsOnlyHelmet(ThingDef def)
        {
            ApparelProperties apparel = def.apparel;
            if (apparel?.renderSkipFlags == null || apparel.renderSkipFlags.Contains(RenderSkipFlagDefOf.Hair)
                || !apparel.renderSkipFlags.Any(f => f.defName == "Weazel_Ears")) return false;
            if (def.modContentPack == null || !def.modContentPack.PackageIdPlayerFacing.EqualsIgnoreCase(WeazelModeId)) return false;
            return apparel.bodyPartGroups.Contains(BodyPartGroupDefOf.UpperHead) || apparel.bodyPartGroups.Contains(BodyPartGroupDefOf.FullHead);
        }

        // Main thread: called whenever the hair node (re)builds its graphic, which includes every apparel change.
        public static void Prepare(PawnRenderNode_Hair node, Pawn pawn, Graphic hair)
        {
            trims.Remove(node);
            if (!WeazelBehaviorExperimentsMod.Settings.helmetHair || hair == null || pawn.apparel == null) return;
            Apparel worn = null;
            foreach (Apparel ap in pawn.apparel.WornApparel)
                if (helmets.Contains(ap.def)) worn = ap;
            if (worn == null || !UnityData.IsInMainThread) return;
            if (!node.tree.TryGetNodeByTag(PawnRenderNodeTagDefOf.ApparelHead, out PawnRenderNode root) || root.children == null) return;
            PawnRenderNode helmetNode = root.children.FirstOrDefault(c => c.apparel == worn);
            if (helmetNode == null || hair.EastFlipped) return;
            if (!ApparelGraphicRecordGetter.TryGetGraphicApparel(worn, pawn.story.bodyType, pawn.Drawer.renderer.StatueColor.HasValue, out ApparelGraphicRecord record)
                || record.graphic.EastFlipped) return;

            bool closed = worn.def.apparel.bodyPartGroups.Contains(BodyPartGroupDefOf.FullHead);
            var trim = new Trim { helmet = helmetNode };
            bool missing = false;
            for (int i = 0; i < 4; i++)
            {
                var rot = new Rot4(i);
                // A mirrored west side uses the east picture; the mesh does the mirroring.
                Rot4 source = rot == Rot4.West && hair.WestFlipped ? Rot4.East : rot;
                Material hairMat = hair.MatAt(rot);
                if (!(hairMat?.mainTexture is Texture2D hairTex) || !(record.graphic.MatAt(source)?.mainTexture is Texture2D helmetTex)) return;
                var parms = new PawnDrawParms { pawn = pawn, facing = source };
                Mesh hairMesh = node.GetMesh(parms), helmetMesh = helmetNode.GetMesh(parms);
                if (hairMesh == null || helmetMesh == null) return;
                DrawData draw = helmetNode.Props.drawData;
                var placement = new Placement(hairMesh.bounds.size, helmetMesh.bounds.size * (draw?.ScaleFor(pawn) ?? 1f), draw?.OffsetForRot(source) ?? Vector3.zero);
                trim.original[i] = hairMat;
                // Which way a closed helmet's face points in a side picture; 0 for other pictures and open helmets.
                int face = closed && source.IsHorizontal ? (source == Rot4.East ? 1 : -1) : 0;
                var key = new BakeKey(hairTex, helmetTex, source.IsHorizontal, closed, face, placement);
                if (!baked.TryGetValue(key, out Texture2D texture))
                {
                    if (CanWait)
                    {
                        if (queued.Add(key)) bakeQueue.Enqueue(key);
                        waiting[pawn] = key;
                        missing = true;
                        continue;
                    }
                    texture = Bake(key);
                }
                trim.trimmed[i] = MaterialFor(hairMat, texture);
            }
            if (missing) return;
            trims.Add(node, trim);
        }

        // May run off the main thread, so it only picks between materials Prepare made.
        public static Material Choose(PawnRenderNode node, PawnDrawParms parms, Material material)
        {
            if (material == null || !trims.TryGetValue(node, out Trim trim)) return material;
            // Another mod or a preference can hide the helmet itself; the full hair belongs there then.
            if (!trim.helmet.parent.Worker.CanDrawNow(trim.helmet.parent, parms) || !trim.helmet.Worker.CanDrawNow(trim.helmet, parms)) return material;
            int rot = (parms.flipHead ? parms.facing.Opposite : parms.facing).AsInt;
            if (material == trim.original[rot]) return trim.trimmed[rot];
            return material == InvisibilityMatPool.GetInvisibleMat(trim.original[rot]) ? InvisibilityMatPool.GetInvisibleMat(trim.trimmed[rot]) : material;
        }

        private static Material MaterialFor(Material original, Texture2D texture)
        {
            if (!materials.TryGetValue((original, texture), out Material material))
            {
                material = new Material(original) { mainTexture = texture };
                materials[(original, texture)] = material;
            }
            // Create the invisible variants here: the pool may only grow on the main thread.
            InvisibilityMatPool.GetInvisibleMat(original);
            InvisibilityMatPool.GetInvisibleMat(material);
            return material;
        }

        // Without a map there is no frame update to work through the queue (new colonist screen, caravans only).
        private static bool CanWait => Current.ProgramState == ProgramState.Playing && Find.Maps.Count > 0;

        // Called every frame from each map; bakes at most one picture per frame.
        public static void Update()
        {
            if (bakeQueue.Count == 0 || lastBakeFrame == Time.frameCount) return;
            lastBakeFrame = Time.frameCount;
            BakeKey key = bakeQueue.Dequeue();
            queued.Remove(key);
            Bake(key);
            // A pawn still missing another picture just queues up again for it.
            foreach (Pawn pawn in waiting.Where(w => w.Value.Equals(key)).Select(w => w.Key).ToList())
            {
                waiting.Remove(pawn);
                if (!pawn.Destroyed) pawn.Drawer.renderer.SetAllGraphicsDirty();
            }
        }

        private static Texture2D Bake(BakeKey key)
        {
            Texture2D texture;
            try
            {
                texture = HelmetHairBaker.Bake(key.hair, key.helmet, key.side, key.closed, key.face, key.placement);
            }
            catch (Exception e)
            {
                Log.Error($"[Weazel Behavior Experiments] Could not trim {key.hair.name} to {key.helmet.name}, drawing the full hair: {e}");
                texture = key.hair;
            }
            baked[key] = texture;
            return texture;
        }

        public static void RefreshAllPawns()
        {
            if (Current.ProgramState != ProgramState.Playing) return;
            foreach (Pawn pawn in PawnsFinder.AllMapsAndWorld_Alive)
                if (pawn.apparel != null && pawn.apparel.WornApparel.Any(a => helmets.Contains(a.def)))
                    pawn.Drawer.renderer.SetAllGraphicsDirty();
        }
    }

    public readonly struct BakeKey : IEquatable<BakeKey>
    {
        public readonly Texture2D hair, helmet;
        public readonly bool side, closed;
        public readonly int face;
        public readonly Placement placement;

        public BakeKey(Texture2D hair, Texture2D helmet, bool side, bool closed, int face, Placement placement)
        {
            this.hair = hair;
            this.helmet = helmet;
            this.side = side;
            this.closed = closed;
            this.face = face;
            this.placement = placement;
        }

        public bool Equals(BakeKey o) => ReferenceEquals(hair, o.hair) && ReferenceEquals(helmet, o.helmet) && side == o.side && closed == o.closed && face == o.face && placement.Equals(o.placement);
        public override bool Equals(object obj) => obj is BakeKey o && Equals(o);
        public override int GetHashCode() => (RuntimeHelpers.GetHashCode(hair), RuntimeHelpers.GetHashCode(helmet), side, closed, face, placement).GetHashCode();
    }

    // Where the helmet sits relative to the hair, in cells. Children and other head sizes get their own picture.
    public readonly struct Placement : IEquatable<Placement>
    {
        public readonly Vector2 hairSize, helmetSize, offset;

        public Placement(Vector3 hairSize, Vector3 helmetSize, Vector3 offset)
        {
            this.hairSize = Round(hairSize);
            this.helmetSize = Round(helmetSize);
            this.offset = Round(offset);
        }

        private static Vector2 Round(Vector3 v) => new Vector2(Mathf.Round(v.x * 1000f) / 1000f, Mathf.Round(v.z * 1000f) / 1000f);

        public bool Equals(Placement o) => hairSize == o.hairSize && helmetSize == o.helmetSize && offset == o.offset;
        public override bool Equals(object obj) => obj is Placement o && Equals(o);
        public override int GetHashCode() => (hairSize, helmetSize, offset).GetHashCode();
    }

    [HarmonyPatch(typeof(PawnRenderNode_Hair), nameof(PawnRenderNode_Hair.GraphicFor))]
    public static class Patch_HairGraphicFor
    {
        public static void Postfix(PawnRenderNode_Hair __instance, Pawn pawn, Graphic __result) => HelmetHair.Prepare(__instance, pawn, __result);
    }

    [HarmonyPatch(typeof(PawnRenderNodeWorker), nameof(PawnRenderNodeWorker.GetFinalizedMaterial))]
    public static class Patch_GetFinalizedMaterial
    {
        public static void Postfix(PawnRenderNode node, PawnDrawParms parms, ref Material __result)
        {
            if (node is PawnRenderNode_Hair) __result = HelmetHair.Choose(node, parms, __result);
        }
    }
}
