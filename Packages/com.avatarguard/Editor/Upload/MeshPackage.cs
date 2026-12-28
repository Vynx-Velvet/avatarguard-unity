using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace AvatarGuard.Editor.Upload
{
    /// <summary>
    /// Binary wire format for sending meshes to the backend and receiving the
    /// scrambled version back. Matches the backend's lib/meshPackage.ts
    /// definition byte-for-byte.
    ///
    /// Layout summary:
    ///   magic "AGMPKv1\0" (8)
    ///   u32 flags (0)
    ///   u32 meshCount
    ///   for each mesh:
    ///     u32 nameLen
    ///     bytes name (padded to 4)
    ///     u32 vertexCount
    ///     u32 streams (bitmask: positions=0x1, normals=0x2, tangents=0x4, uv0=0x8, boneWeights=0x80, blendPos=0x100)
    ///     per-stream float32 data
    ///     u32 subMeshCount
    ///     for each subMesh:
    ///       u32 indexCount
    ///       u32 topology (0=tri, 1=line)
    ///       u32[] indices
    /// </summary>
    public static class MeshPackage
    {
        private const uint STREAM_POSITIONS = 0x1;
        private const uint STREAM_NORMALS = 0x2;
        private const uint STREAM_TANGENTS = 0x4;
        private const uint STREAM_UV0 = 0x8;
        private const uint STREAM_BONE_WEIGHTS = 0x80;

        public class PackagedMesh
        {
            public string name;
            public Mesh unityMesh;  // used by the writer to pull streams out
        }

        public static byte[] EncodeFromMeshes(IList<PackagedMesh> meshes)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            w.Write(Encoding.ASCII.GetBytes("AGMPKv1\0"));
            w.Write((uint)0); // flags
            w.Write((uint)meshes.Count);
            foreach (var m in meshes) WriteMesh(w, m);
            return ms.ToArray();
        }

        private static void WriteMesh(BinaryWriter w, PackagedMesh pm)
        {
            byte[] nameBytes = Encoding.UTF8.GetBytes(pm.name ?? "mesh");
            w.Write((uint)nameBytes.Length);
            w.Write(nameBytes);
            int pad = (4 - (nameBytes.Length % 4)) % 4;
            for (int i = 0; i < pad; i++) w.Write((byte)0);

            var mesh = pm.unityMesh;
            w.Write((uint)mesh.vertexCount);

            uint streams = STREAM_POSITIONS;
            if (mesh.normals != null && mesh.normals.Length == mesh.vertexCount) streams |= STREAM_NORMALS;
            if (mesh.tangents != null && mesh.tangents.Length == mesh.vertexCount) streams |= STREAM_TANGENTS;
            Vector2[] uv0 = mesh.uv;
            if (uv0 != null && uv0.Length == mesh.vertexCount) streams |= STREAM_UV0;
            BoneWeight[] bw = mesh.boneWeights;
            if (bw != null && bw.Length == mesh.vertexCount) streams |= STREAM_BONE_WEIGHTS;
            w.Write(streams);

            // positions
            foreach (var p in mesh.vertices) { w.Write(p.x); w.Write(p.y); w.Write(p.z); }
            // normals
            if ((streams & STREAM_NORMALS) != 0)
                foreach (var n in mesh.normals) { w.Write(n.x); w.Write(n.y); w.Write(n.z); }
            // tangents (float4)
            if ((streams & STREAM_TANGENTS) != 0)
                foreach (var t in mesh.tangents) { w.Write(t.x); w.Write(t.y); w.Write(t.z); w.Write(t.w); }
            // uv0
            if ((streams & STREAM_UV0) != 0)
                foreach (var u in uv0) { w.Write(u.x); w.Write(u.y); }
            // bone weights: pack 4 weights + 4 indices as 8 floats
            if ((streams & STREAM_BONE_WEIGHTS) != 0)
            {
                foreach (var b in bw)
                {
                    w.Write(b.weight0); w.Write(b.weight1); w.Write(b.weight2); w.Write(b.weight3);
                    // Index is int; cast to float bits preserving value exactly for small positive ints.
                    w.Write((float)b.boneIndex0);
                    w.Write((float)b.boneIndex1);
                    w.Write((float)b.boneIndex2);
                    w.Write((float)b.boneIndex3);
                }
            }

            // submeshes
            int subCount = mesh.subMeshCount;
            w.Write((uint)subCount);
            for (int sm = 0; sm < subCount; sm++)
            {
                int[] idx = mesh.GetIndices(sm);
                var topo = mesh.GetTopology(sm);
                uint topoCode = topo == MeshTopology.Lines ? 1u : 0u;
                w.Write((uint)idx.Length);
                w.Write(topoCode);
                foreach (int i in idx) w.Write((uint)i);
            }
        }

        // --- Decoding (scrambled result from server) -----------------------

        public class DecodedMesh
        {
            public string name;
            public int vertexCount;
            public uint streams;
            public Vector3[] positions;
            public Vector3[] normals;
            public Vector4[] tangents;
            public Vector2[] uv0;
            public BoneWeight[] boneWeights;
            public List<(int[] indices, MeshTopology topology)> subMeshes = new();
        }

        public static List<DecodedMesh> Decode(byte[] data)
        {
            using var ms = new MemoryStream(data);
            using var r = new BinaryReader(ms);
            byte[] magic = r.ReadBytes(8);
            string ms_ = Encoding.ASCII.GetString(magic);
            if (ms_ != "AGMPKv1\0") throw new Exception("bad mesh package magic: " + ms_);
            uint flags = r.ReadUInt32();
            if (flags != 0) throw new Exception("unknown flags " + flags);
            uint meshCount = r.ReadUInt32();
            var result = new List<DecodedMesh>();
            for (int i = 0; i < meshCount; i++) result.Add(ReadMesh(r));
            return result;
        }

        private static DecodedMesh ReadMesh(BinaryReader r)
        {
            var d = new DecodedMesh();
            uint nameLen = r.ReadUInt32();
            byte[] nameBytes = r.ReadBytes((int)nameLen);
            d.name = Encoding.UTF8.GetString(nameBytes);
            int pad = (4 - ((int)nameLen % 4)) % 4;
            r.ReadBytes(pad);
            d.vertexCount = (int)r.ReadUInt32();
            d.streams = r.ReadUInt32();

            d.positions = new Vector3[d.vertexCount];
            for (int i = 0; i < d.vertexCount; i++)
                d.positions[i] = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());

            if ((d.streams & STREAM_NORMALS) != 0)
            {
                d.normals = new Vector3[d.vertexCount];
                for (int i = 0; i < d.vertexCount; i++)
                    d.normals[i] = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            }
            if ((d.streams & STREAM_TANGENTS) != 0)
            {
                d.tangents = new Vector4[d.vertexCount];
                for (int i = 0; i < d.vertexCount; i++)
                    d.tangents[i] = new Vector4(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            }
            if ((d.streams & STREAM_UV0) != 0)
            {
                d.uv0 = new Vector2[d.vertexCount];
                for (int i = 0; i < d.vertexCount; i++)
                    d.uv0[i] = new Vector2(r.ReadSingle(), r.ReadSingle());
            }
            if ((d.streams & STREAM_BONE_WEIGHTS) != 0)
            {
                d.boneWeights = new BoneWeight[d.vertexCount];
                for (int i = 0; i < d.vertexCount; i++)
                {
                    var b = new BoneWeight
                    {
                        weight0 = r.ReadSingle(),
                        weight1 = r.ReadSingle(),
                        weight2 = r.ReadSingle(),
                        weight3 = r.ReadSingle(),
                        boneIndex0 = (int)r.ReadSingle(),
                        boneIndex1 = (int)r.ReadSingle(),
                        boneIndex2 = (int)r.ReadSingle(),
                        boneIndex3 = (int)r.ReadSingle(),
                    };
                    d.boneWeights[i] = b;
                }
            }

            uint subCount = r.ReadUInt32();
            for (int sm = 0; sm < subCount; sm++)
            {
                uint indexCount = r.ReadUInt32();
                uint topoCode = r.ReadUInt32();
                int[] indices = new int[indexCount];
                for (int i = 0; i < indexCount; i++) indices[i] = (int)r.ReadUInt32();
                d.subMeshes.Add((indices, topoCode == 1 ? MeshTopology.Lines : MeshTopology.Triangles));
            }
            return d;
        }

        public static void ApplyToMesh(Mesh m, DecodedMesh d)
        {
            m.Clear();
            m.indexFormat = d.vertexCount > 65535
                ? UnityEngine.Rendering.IndexFormat.UInt32
                : UnityEngine.Rendering.IndexFormat.UInt16;
            m.vertices = d.positions;
            if (d.normals != null) m.normals = d.normals;
            if (d.tangents != null) m.tangents = d.tangents;
            if (d.uv0 != null) m.uv = d.uv0;
            if (d.boneWeights != null) m.boneWeights = d.boneWeights;
            m.subMeshCount = d.subMeshes.Count;
            for (int i = 0; i < d.subMeshes.Count; i++)
                m.SetIndices(d.subMeshes[i].indices, d.subMeshes[i].topology, i);
            m.RecalculateBounds();
        }
    }
}
