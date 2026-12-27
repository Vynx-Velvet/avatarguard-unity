using System.Collections.Generic;
using UnityEngine;

namespace AvatarGuard.Editor.Upload
{
    /// <summary>
    /// Builds a tessellated bounding-cage mesh skinned to the avatar's bones.
    ///
    /// The cage is a solid grid of N^3 vertices filling the avatar's bind-pose bounds.
    /// Each vertex is weighted to the (up to) 4 nearest bones, and carries its bind-pose
    /// WORLD position as UV1 so the impostor fragment shader can recover bind-space
    /// coordinates after Unity's GPU skinning deforms the cage.
    ///
    /// Using this on a SkinnedMeshRenderer with the same bones/root as the original avatar
    /// gives genuine per-bone deformation: as the humanoid Animator moves the arms/legs/
    /// torso/etc., the cage deforms, and every pixel inside it raymarches the SDF at the
    /// correct bind-pose coordinate. The approximation is "cage-smooth" (dependent on the
    /// grid density) rather than per-triangle exact, but it animates.
    /// </summary>
    public static class CageBuilder
    {
        /// <summary>Resolution per axis; total vertex count = N^3. 8 ≈ 512 verts, cheap.</summary>
        public const int DefaultResolution = 16;

        public static Mesh BuildCage(
            Transform[] bones, Matrix4x4[] bindposes,
            Vector3 boundsMinWorld, Vector3 boundsMaxWorld,
            Transform rendererRoot,
            int resolution = DefaultResolution)
        {
            if (bones == null || bones.Length == 0) return BuildStaticBoundsCube(boundsMinWorld, boundsMaxWorld);
            resolution = Mathf.Max(2, resolution);

            // Convert world bounds into rendererRoot local space because SkinnedMeshRenderer.rootBone
            // is the frame vertex positions live in. Fall back to world if no root.
            var w2l = rendererRoot != null ? rendererRoot.worldToLocalMatrix : Matrix4x4.identity;
            var l2w = rendererRoot != null ? rendererRoot.localToWorldMatrix : Matrix4x4.identity;

            // Compute per-bone world position at bind time (bindposes are bone's inverse world
            // transform — bone's world at bind = bindpose inverse). Use that for nearest-bone
            // lookup in world space so cage vertices track the nearest skeletal point.
            var boneBindWorld = new Vector3[bones.Length];
            for (int b = 0; b < bones.Length; b++)
            {
                if (b < bindposes.Length) { var inv = bindposes[b].inverse; boneBindWorld[b] = inv.MultiplyPoint3x4(Vector3.zero); }
                else if (bones[b] != null) boneBindWorld[b] = bones[b].position;
            }

            int N = resolution; int NV = N * N * N;
            var vertsLocal = new Vector3[NV];
            var uv1 = new Vector2[NV]; // unused (padding to make sure UV1 slot is reserved)
            var uv2 = new List<Vector4>(NV);
            var normals = new Vector3[NV];
            var tangents = new Vector4[NV];
            var bw = new BoneWeight[NV];

            for (int kz = 0; kz < N; kz++)
            {
                float fz = (N == 1) ? 0.5f : (kz / (float)(N - 1));
                for (int jy = 0; jy < N; jy++)
                {
                    float fy = (N == 1) ? 0.5f : (jy / (float)(N - 1));
                    for (int ix = 0; ix < N; ix++)
                    {
                        float fx = (N == 1) ? 0.5f : (ix / (float)(N - 1));
                        int vi = (kz * N + jy) * N + ix;
                        Vector3 worldP = new Vector3(
                            Mathf.Lerp(boundsMinWorld.x, boundsMaxWorld.x, fx),
                            Mathf.Lerp(boundsMinWorld.y, boundsMaxWorld.y, fy),
                            Mathf.Lerp(boundsMinWorld.z, boundsMaxWorld.z, fz));
                        vertsLocal[vi] = w2l.MultiplyPoint3x4(worldP);
                        // Carry the bind-pose WORLD position as UV2 (not touched by GPU skinning
                        // nor by position interpolation — stays constant at render time, ready for
                        // the fragment shader to sample the SDF at bind space).
                        uv2.Add(new Vector4(worldP.x, worldP.y, worldP.z, 1f));
                        // Normal + tangent from the nearest bone's bind-pose axes. After Unity GPU
                        // skinning rotates the vertex by the bone's current→bind matrix, the fragment
                        // shader can compare these with the posed axes to recover the per-pixel
                        // rotation and properly rotate the view ray into bind space (kills the
                        // "skin slides instead of rotates" artifact of pure-translation cages).
                        int nearestB = NearestBoneIndex(worldP, boneBindWorld);
                        Quaternion br = (nearestB >= 0 && nearestB < bones.Length && bones[nearestB] != null)
                            ? bones[nearestB].rotation : Quaternion.identity;
                        normals[vi] = br * Vector3.up;
                        var tDir = br * Vector3.right;
                        tangents[vi] = new Vector4(tDir.x, tDir.y, tDir.z, 1f);
                        bw[vi] = NearestBoneWeights(worldP, boneBindWorld);
                    }
                }
            }

            // Triangulate the 6 faces of the grid (interior is unused for rendering).
            var tris = new List<int>(N * N * 12);
            void addQuad(int a, int b, int c, int d) { tris.Add(a); tris.Add(b); tris.Add(c); tris.Add(a); tris.Add(c); tris.Add(d); }
            int Idx(int x, int y, int z) => (z * N + y) * N + x;
            for (int a = 0; a < N - 1; a++)
            for (int b = 0; b < N - 1; b++)
            {
                addQuad(Idx(a, b, 0), Idx(a + 1, b, 0), Idx(a + 1, b + 1, 0), Idx(a, b + 1, 0));
                addQuad(Idx(a + 1, b, N - 1), Idx(a, b, N - 1), Idx(a, b + 1, N - 1), Idx(a + 1, b + 1, N - 1));
                addQuad(Idx(0, a, b), Idx(0, a + 1, b), Idx(0, a + 1, b + 1), Idx(0, a, b + 1));
                addQuad(Idx(N - 1, a + 1, b), Idx(N - 1, a, b), Idx(N - 1, a, b + 1), Idx(N - 1, a + 1, b + 1));
                addQuad(Idx(a, 0, b), Idx(a + 1, 0, b), Idx(a + 1, 0, b + 1), Idx(a, 0, b + 1));
                addQuad(Idx(a + 1, N - 1, b), Idx(a, N - 1, b), Idx(a, N - 1, b + 1), Idx(a + 1, N - 1, b + 1));
            }

            var m = new Mesh { name = "AG_Cage", indexFormat = NV > 65535 ? UnityEngine.Rendering.IndexFormat.UInt32 : UnityEngine.Rendering.IndexFormat.UInt16 };
            m.vertices = vertsLocal;
            m.normals = normals;
            m.tangents = tangents;
            m.uv = uv1;
            m.SetUVs(1, uv2);
            m.boneWeights = bw;
            m.bindposes = bindposes;
            m.triangles = tris.ToArray();
            m.RecalculateBounds();
            return m;
        }

        private static int NearestBoneIndex(Vector3 p, Vector3[] bonePos)
        {
            int best = -1; float bestD2 = float.MaxValue;
            for (int i = 0; i < bonePos.Length; i++) { float d = (bonePos[i] - p).sqrMagnitude; if (d < bestD2) { bestD2 = d; best = i; } }
            return best;
        }

        private static BoneWeight NearestBoneWeights(Vector3 p, Vector3[] bonePos)
        {
            // Pick the 4 nearest bones by inverse-distance weighting.
            int b0 = -1, b1 = -1, b2 = -1, b3 = -1;
            float d0 = float.MaxValue, d1 = float.MaxValue, d2 = float.MaxValue, d3 = float.MaxValue;
            for (int i = 0; i < bonePos.Length; i++)
            {
                float d = (bonePos[i] - p).sqrMagnitude;
                if (d < d0) { d3 = d2; b3 = b2; d2 = d1; b2 = b1; d1 = d0; b1 = b0; d0 = d; b0 = i; }
                else if (d < d1) { d3 = d2; b3 = b2; d2 = d1; b2 = b1; d1 = d; b1 = i; }
                else if (d < d2) { d3 = d2; b3 = b2; d2 = d; b2 = i; }
                else if (d < d3) { d3 = d; b3 = i; }
            }
            float w0 = d0 < 1e-9f ? 1e9f : 1f / d0;
            float w1 = b1 < 0 ? 0 : (d1 < 1e-9f ? 1e9f : 1f / d1);
            float w2 = b2 < 0 ? 0 : (d2 < 1e-9f ? 1e9f : 1f / d2);
            float w3 = b3 < 0 ? 0 : (d3 < 1e-9f ? 1e9f : 1f / d3);
            float s = w0 + w1 + w2 + w3; if (s <= 0) s = 1;
            return new BoneWeight
            {
                boneIndex0 = Mathf.Max(0, b0), boneIndex1 = Mathf.Max(0, b1), boneIndex2 = Mathf.Max(0, b2), boneIndex3 = Mathf.Max(0, b3),
                weight0 = w0 / s, weight1 = w1 / s, weight2 = w2 / s, weight3 = w3 / s,
            };
        }

        public static Mesh BuildStaticBoundsCube(Vector3 mn, Vector3 mx)
        {
            var m = new Mesh { name = "AG_ImpostorBounds" };
            var v = new Vector3[]
            {
                new Vector3(mn.x, mn.y, mn.z), new Vector3(mx.x, mn.y, mn.z),
                new Vector3(mx.x, mx.y, mn.z), new Vector3(mn.x, mx.y, mn.z),
                new Vector3(mn.x, mn.y, mx.z), new Vector3(mx.x, mn.y, mx.z),
                new Vector3(mx.x, mx.y, mx.z), new Vector3(mn.x, mx.y, mx.z),
            };
            // UV2 = bind-pose world = own position (no skinning present).
            var uv2 = new List<Vector4>();
            foreach (var p in v) uv2.Add(new Vector4(p.x, p.y, p.z, 1));
            var t = new int[]
            {
                0,1,2, 0,2,3,  5,4,7, 5,7,6,
                4,0,3, 4,3,7,  1,5,6, 1,6,2,
                3,2,6, 3,6,7,  4,5,1, 4,1,0,
            };
            m.vertices = v; m.triangles = t;
            m.SetUVs(1, uv2);
            var normals = new Vector3[v.Length];
            var tangents = new Vector4[v.Length];
            for (int i = 0; i < v.Length; i++) { normals[i] = Vector3.up; tangents[i] = new Vector4(1, 0, 0, 1); }
            m.normals = normals; m.tangents = tangents;
            m.RecalculateBounds();
            return m;
        }
    }
}
