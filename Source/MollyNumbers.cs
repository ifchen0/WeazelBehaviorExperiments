using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;

namespace WeazelBehaviorExperiments
{
    // Paints the number at the end of a molly's name ("Molly 7") on its hull.
    // The game finds this class by itself when it builds a pawn's render tree.
    public class MollyNumberSetup : DynamicPawnRenderNodeSetup
    {
        private const string MollyDefName = "Weazel_Mechaffalo";

        public override bool HumanlikeOnly => false;

        public override IEnumerable<(PawnRenderNode node, PawnRenderNode parent)> GetDynamicNodes(Pawn pawn, PawnRenderTree tree)
        {
            if (pawn.def.defName != MollyDefName || !tree.TryGetNodeByTag(PawnRenderNodeTagDefOf.Body, out PawnRenderNode body)) yield break;
            var props = new PawnRenderNodeProperties
            {
                debugLabel = "Molly number",
                nodeClass = typeof(PawnRenderNode_MollyNumber),
                workerClass = typeof(PawnRenderNodeWorker_MollyNumber),
                pawnType = PawnRenderNodeProperties.RenderNodePawnType.Any,
                useGraphic = false,
                // Above the body (0), below wounds (3) and the pack (5).
                baseLayer = 2f,
            };
            yield return (new PawnRenderNode_MollyNumber(pawn, props, tree), body);
        }
    }

    public class PawnRenderNode_MollyNumber : PawnRenderNode
    {
        private Name readName;
        private bool read;

        // Up to MollyNumberArt.MaxDigits digits; empty when the name does not end in a number.
        public string Digits { get; private set; } = "";
        public bool ShownSetting { get; private set; }

        public PawnRenderNode_MollyNumber(Pawn pawn, PawnRenderNodeProperties props, PawnRenderTree tree) : base(pawn, props, tree) { }

        public override GraphicMeshSet MeshSetFor(Pawn pawn) => null;

        // Renaming replaces the Name object and does not redraw the pawn, so both changes are picked up here.
        public override bool RecacheRequested =>
            base.RecacheRequested || !read || !ReferenceEquals(readName, tree.pawn.Name)
            || ShownSetting != WeazelBehaviorExperimentsMod.Settings.mollyNumbers;

        public void Refresh()
        {
            ShownSetting = WeazelBehaviorExperimentsMod.Settings.mollyNumbers;
            if (read && ReferenceEquals(readName, tree.pawn.Name)) return;
            readName = tree.pawn.Name;
            read = true;
            Digits = TrailingDigits(readName?.ToStringShort);
        }

        // NameSingle.Number only knows names the game numbered, not ones the player typed.
        private static string TrailingDigits(string name)
        {
            if (name.NullOrEmpty()) return "";
            int start = name.Length;
            while (start > 0 && name.Length - start < MollyNumberArt.MaxDigits && name[start - 1] >= '0' && name[start - 1] <= '9') start--;
            return name.Substring(start);
        }
    }

    public class PawnRenderNodeWorker_MollyNumber : PawnRenderNodeWorker
    {
        public override bool CanDrawNow(PawnRenderNode node, PawnDrawParms parms)
        {
            var number = (PawnRenderNode_MollyNumber)node;
            number.Refresh();
            return number.ShownSetting && number.Digits.Length > 0 && !parms.flags.FlagSet(PawnRenderFlags.Invisible)
                && base.CanDrawNow(node, parms);
        }

        public override void AppendDrawRequests(PawnRenderNode node, PawnDrawParms parms, List<PawnGraphicDrawRequest> requests)
        {
            string digits = ((PawnRenderNode_MollyNumber)node).Digits;
            for (int i = 0; i < digits.Length; i++)
                requests.Add(new PawnGraphicDrawRequest(node, MollyNumberArt.MeshFor(parms.facing, digits.Length, i),
                    MollyNumberArt.MaterialFor(parms.facing, digits[i] - '0')));
        }

        // The base method returns null for a node without a graphic, which PawnRenderTree.Draw cannot handle.
        public override MaterialPropertyBlock GetMaterialPropertyBlock(PawnRenderNode node, Material material, PawnDrawParms parms)
        {
            MaterialPropertyBlock block = node.MatPropBlock;
            block.SetColor(ShaderPropertyIDs.Color, parms.Statue ? parms.statueColor.Value : parms.tint * material.color);
            return block;
        }

        // The meshes are for a body of size 1; calves use the same texture at a smaller size.
        public override Vector3 ScaleFor(PawnRenderNode node, PawnDrawParms parms)
        {
            Vector2 size = node.parent?.PrimaryGraphic?.drawSize ?? Vector2.one;
            return base.ScaleFor(node, parms).ScaledBy(new Vector3(size.x, 1f, size.y));
        }
    }

    // Everything is built once at startup: pawns are prepared for drawing off the main thread, where Unity objects cannot be made.
    [StaticConstructorOnStartup]
    public static class MollyNumberArt
    {
        public const int MaxDigits = 3;

        // A digit cell of the textures, in stroke grid units. Must match make_digits.py.
        private const float CellWidth = 5.55f, CellHeight = 8.55f, InkHeight = 7.75f;

        // Where the number goes, in pixels of the 512 px body texture, y down.
        private struct Spot
        {
            public float x, y, height;
            // Letters painted on the roof look wider the flatter the roof is seen.
            public float stretch;
            // Width of the far edge compared with the near one.
            public float farEdge;
            public bool upsideDown;
        }

        // Same size and place in both views: on the roof, touching the back of the stripe. Painted to be read from behind,
        // so it is upside down in the front view.
        private static readonly Spot South = new Spot { x = 256f, y = 157f, height = 34f, stretch = 1.75f, farEdge = 0.9f, upsideDown = true };
        private static readonly Spot North = new Spot { x = 256f, y = 195f, height = 34f, stretch = 1.75f, farEdge = 0.9f };
        private static readonly Spot East = new Spot { x = 158f, y = 237f, height = 38f, stretch = 1f, farEdge = 1f };
        // The body is mirrored in this view. The digits must not be, so only the place is.
        private static readonly Spot West = new Spot { x = 512f - 158f, y = 237f, height = 38f, stretch = 1f, farEdge = 1f };

        // The hull stripe's paint, slightly dulled: grey on the roof, blue on the shaded sides.
        private static readonly Color RoofPaint = new Color32(197, 197, 204, 255), SidePaint = new Color32(140, 157, 191, 255);

        private static readonly Mesh[,,] Meshes = new Mesh[4, MaxDigits + 1, MaxDigits];
        private static readonly Material[] RoofMats = new Material[10], SideMats = new Material[10];

        static MollyNumberArt()
        {
            for (int d = 0; d < 10; d++)
            {
                RoofMats[d] = MaterialPool.MatFrom("WBE/MollyNumber/" + d, ShaderDatabase.Cutout, RoofPaint);
                SideMats[d] = MaterialPool.MatFrom("WBE/MollyNumber/" + d, ShaderDatabase.Cutout, SidePaint);
            }
            foreach (Rot4 rot in Rot4.AllRotations)
            {
                Spot spot = rot == Rot4.South ? South : rot == Rot4.North ? North : rot == Rot4.East ? East : West;
                for (int count = 1; count <= MaxDigits; count++)
                    for (int i = 0; i < count; i++)
                        Meshes[rot.AsInt, count, i] = MakeMesh(spot, count, i);
            }
        }

        public static Mesh MeshFor(Rot4 facing, int count, int index) => Meshes[facing.AsInt, count, index];

        public static Material MaterialFor(Rot4 facing, int digit) => (facing.IsHorizontal ? SideMats : RoofMats)[digit];

        // One digit, cut into strips so that narrowing the far edge does not bend it along the quad's diagonal.
        private static Mesh MakeMesh(Spot spot, int count, int index)
        {
            const int Strips = 4;
            float unit = spot.height / InkHeight;
            float width = CellWidth * unit * spot.stretch, height = CellHeight * unit;
            float left = (index - count / 2f) * width;
            var verts = new Vector3[(Strips + 1) * 2];
            var uvs = new Vector2[verts.Length];
            var tris = new int[Strips * 6];
            for (int row = 0; row <= Strips; row++)
            {
                float down = (float)row / Strips; // 0 = top of the digit
                for (int side = 0; side < 2; side++)
                {
                    float x = left + side * width, y = (down - 0.5f) * height;
                    if (spot.upsideDown)
                    {
                        x = -x;
                        y = -y;
                    }
                    x *= Mathf.Lerp(spot.farEdge, 1f, y / height + 0.5f);
                    int v = row * 2 + side;
                    verts[v] = OnBody((spot.x + x) / 512f - 0.5f, 0.5f - (spot.y + y) / 512f);
                    uvs[v] = new Vector2(side, 1f - down);
                }
                if (row == Strips) continue;
                int a = row * 2, t = row * 6;
                tris[t] = a;
                tris[t + 1] = a + 1;
                tris[t + 2] = a + 3;
                tris[t + 3] = a;
                tris[t + 4] = a + 3;
                tris[t + 5] = a + 2;
            }
            var mesh = new Mesh { name = "WBE molly number", vertices = verts, uv = uvs, triangles = tris };
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        // Vanilla body planes are tilted (MeshMakerPlanes, backLift). Following the tilt keeps the paint just above the body.
        private static Vector3 OnBody(float x, float z)
        {
            const float Back = 0.0018292684f, Right = 0.0007317074f;
            float y = z >= x ? Back * (z + 0.5f) : Right * (x + 0.5f) + (Back - Right) * (z + 0.5f);
            return new Vector3(x, y, z);
        }
    }
}
