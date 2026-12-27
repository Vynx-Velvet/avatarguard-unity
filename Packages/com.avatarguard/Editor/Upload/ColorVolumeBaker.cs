using System;
using System.Collections.Generic;
using UnityEngine;

namespace AvatarGuard.Editor.Upload
{
    /// <summary>
    /// Bakes per-voxel RGBA from the source mesh's vertex UVs + material albedo texture.
    ///
    /// For each voxel on or near the mesh surface we find the nearest vertex via a
    /// voxel-space spatial hash, interpolate that vertex's UV, sample the material's
    /// main texture, and write RGB (A=1) into the volume. Voxels with no nearby
    /// vertex (deep interior or outside the mesh) are left transparent.
    ///
    /// Runs client-side because the material texture lives in the Unity project and
    /// never reaches the backend. Output is a Texture3D in RGBA32 format matching
    /// the SDF volume's dimensions and world-space bounds.
    /// </summary>
    public static class ColorVolumeBaker
    {
        public static Texture3D Bake(
            Mesh mesh, Material[] materials, int N,
            Vector3 boundsMin, Vector3 boundsMax,
            float neighborhoodRadiusVoxels = 2.0f,
            Matrix4x4 localToWorld = default)
        {
            // Vertex positions are mesh-local; bounds are typically in the SAME space the caller
            // sampled the SDF from (bind-pose WORLD when called from the impostor pipeline).
            // Transform here so the spatial hash works in that common space.
            if (localToWorld == default) localToWorld = Matrix4x4.identity;
            var localVerts = mesh.vertices;
            var verts = new Vector3[localVerts.Length];
            for (int i = 0; i < localVerts.Length; i++) verts[i] = localToWorld.MultiplyPoint3x4(localVerts[i]);
            var uvs = mesh.uv;
            bool hasUV = uvs != null && uvs.Length == verts.Length;
            Vector3 extent = boundsMax - boundsMin;
            float voxelSize = Mathf.Max(1e-6f, (extent.x + extent.y + extent.z) / (3f * N));

            // For each submesh, resolve the readable albedo texture. Avatar shaders commonly
            // use one of: _MainTex (Built-in / lilToon / Toon / Standard), _BaseMap (URP),
            // _BaseColorMap (HDRP/Lit), _BaseColor (some custom), _Albedo (older). As a last
            // resort, pick the FIRST texture property that holds a non-null Texture2D so we
            // don't fall back to flat gray for materials with a non-standard color slot.
            string[] candidateTexProps = { "_MainTex", "_BaseMap", "_BaseColorMap", "_BaseColor", "_Albedo", "_AlbedoMap", "_MainTexture", "_Diffuse" };
            var readable = new Color32[materials != null ? materials.Length : 0][];
            var texW = new int[readable.Length];
            var texH = new int[readable.Length];
            int foundTex = 0;
            for (int i = 0; i < readable.Length; i++)
            {
                if (materials[i] == null) continue;
                Texture2D tex = materials[i].mainTexture as Texture2D;
                foreach (var propName in candidateTexProps) {
                    if (tex != null) break;
                    if (materials[i].HasProperty(propName)) tex = materials[i].GetTexture(propName) as Texture2D;
                }
                if (tex == null) {
                    var shader = materials[i].shader;
                    int cnt = shader != null ? shader.GetPropertyCount() : 0;
                    for (int pi = 0; pi < cnt && tex == null; pi++) {
                        if (shader.GetPropertyType(pi) != UnityEngine.Rendering.ShaderPropertyType.Texture) continue;
                        var nm = shader.GetPropertyName(pi);
                        var t = materials[i].GetTexture(nm) as Texture2D;
                        if (t != null && t.width > 4 && t.height > 4) tex = t;
                    }
                }
                if (tex == null) continue;
                var copy = CopyReadable(tex);
                if (copy == null) continue;
                readable[i] = copy.GetPixels32();
                texW[i] = copy.width; texH[i] = copy.height;
                foundTex++;
            }
            Debug.Log($"[AvatarGuard] ColorVolumeBaker: {foundTex}/{readable.Length} submesh albedo textures resolved");

            // Map vertex index -> its submesh (so we know which texture to sample).
            int[] vertSubmesh = new int[verts.Length];
            for (int sm = 0; sm < mesh.subMeshCount; sm++)
            {
                var tris = mesh.GetTriangles(sm);
                for (int t = 0; t < tris.Length; t++)
                {
                    int v = tris[t];
                    if (v >= 0 && v < vertSubmesh.Length) vertSubmesh[v] = sm;
                }
            }

            // Voxel-space spatial hash of vertices.
            var bins = new Dictionary<long, List<int>>();
            long key(int ix, int iy, int iz) => (long)ix * 73856093L ^ (long)iy * 19349663L ^ (long)iz * 83492791L;
            Vector3 invExt = new Vector3(N / Mathf.Max(1e-9f, extent.x), N / Mathf.Max(1e-9f, extent.y), N / Mathf.Max(1e-9f, extent.z));
            for (int v = 0; v < verts.Length; v++)
            {
                var p = verts[v] - boundsMin;
                int ix = Mathf.Clamp((int)(p.x * invExt.x), 0, N - 1);
                int iy = Mathf.Clamp((int)(p.y * invExt.y), 0, N - 1);
                int iz = Mathf.Clamp((int)(p.z * invExt.z), 0, N - 1);
                long k = key(ix, iy, iz);
                if (!bins.TryGetValue(k, out var list)) { list = new List<int>(); bins[k] = list; }
                list.Add(v);
            }

            int radius = Mathf.Max(1, Mathf.CeilToInt(neighborhoodRadiusVoxels));
            float maxDist2 = (neighborhoodRadiusVoxels * voxelSize) * (neighborhoodRadiusVoxels * voxelSize);
            var pixels = new Color32[N * N * N];
            Color32 clear = new Color32(191, 186, 178, 0);

            for (int kz = 0; kz < N; kz++)
            {
                float vz = boundsMin.z + (kz + 0.5f) * (extent.z / N);
                for (int jy = 0; jy < N; jy++)
                {
                    float vy = boundsMin.y + (jy + 0.5f) * (extent.y / N);
                    for (int ix = 0; ix < N; ix++)
                    {
                        float vx = boundsMin.x + (ix + 0.5f) * (extent.x / N);

                        int bestV = -1; float bestD2 = maxDist2;
                        for (int dz = -radius; dz <= radius; dz++)
                        for (int dy = -radius; dy <= radius; dy++)
                        for (int dx = -radius; dx <= radius; dx++)
                        {
                            long k = key(ix + dx, jy + dy, kz + dz);
                            if (!bins.TryGetValue(k, out var list)) continue;
                            foreach (var v in list)
                            {
                                var p = verts[v];
                                float ex = p.x - vx, ey = p.y - vy, ez = p.z - vz;
                                float d2 = ex * ex + ey * ey + ez * ez;
                                if (d2 < bestD2) { bestD2 = d2; bestV = v; }
                            }
                        }

                        int idx = kz * N * N + jy * N + ix;
                        if (bestV < 0 || !hasUV) { pixels[idx] = clear; continue; }
                        int sm2 = vertSubmesh[bestV];
                        if (sm2 >= readable.Length || readable[sm2] == null) { pixels[idx] = new Color32(191, 186, 178, 255); continue; }

                        var uv = uvs[bestV];
                        float u = uv.x - Mathf.Floor(uv.x);
                        float v2 = uv.y - Mathf.Floor(uv.y);
                        int tx = Mathf.Clamp((int)(u * texW[sm2]), 0, texW[sm2] - 1);
                        int ty = Mathf.Clamp((int)(v2 * texH[sm2]), 0, texH[sm2] - 1);
                        var c = readable[sm2][ty * texW[sm2] + tx];
                        c.a = 255;
                        pixels[idx] = c;
                    }
                }
            }

            var vol = new Texture3D(N, N, N, TextureFormat.RGBA32, false);
            vol.wrapMode = TextureWrapMode.Clamp;
            vol.filterMode = FilterMode.Bilinear;
            vol.SetPixels32(pixels);
            vol.Apply(updateMipmaps: false, makeNoLongerReadable: true);
            return vol;
        }

        private static Texture2D CopyReadable(Texture2D src)
        {
            if (src == null) return null;
            var rt = RenderTexture.GetTemporary(src.width, src.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            Graphics.Blit(src, rt);
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            var copy = new Texture2D(src.width, src.height, TextureFormat.RGBA32, false, false);
            copy.ReadPixels(new Rect(0, 0, src.width, src.height), 0, 0);
            copy.Apply();
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(rt);
            return copy;
        }
    }
}
