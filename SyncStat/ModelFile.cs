using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SyncStat;

/// <summary>
/// Reads the triangle counts of a .mdl file, versions 5 and 6. Lumina's MdlFile reads the whole
/// file and fails on most version 6 (Dawntrail) models at the bone tables; the meshes and
/// submeshes come before them, so this stops there.
/// </summary>
internal static class ModelFile
{
    private const uint Version5 = 0x01000005;
    private const uint Version6 = 0x01000006;
    private const byte ExtraLods = 0x10; // model header flags 2

    /// <summary>
    /// The triangles of the first level of detail that has meshes, as (attribute mask, triangles)
    /// parts. Triangles of a mesh outside its submeshes are always drawn and have mask 0.
    /// </summary>
    public static List<(uint Mask, long Tris)> Parts(Stream stream)
    {
        using var r = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var version = r.ReadUInt32();
        if (version is not (Version5 or Version6)) throw new InvalidDataException($"model version 0x{version:X8} is not known");
        Skip(r, 8);                             // stack and runtime size
        var declarations = r.ReadUInt16();
        Skip(r, 2 + 4 * 12 + 4);                // material count, buffer offsets and sizes, lod count and flags
        Skip(r, declarations * 136L);           // 17 vertex elements of 8 bytes each
        Skip(r, 4);                             // string count, padding
        Skip(r, r.ReadUInt32());                // strings

        var header = stream.Position;           // model header, 56 bytes
        Skip(r, 4);                             // radius
        var meshCount = r.ReadUInt16();
        var attributeCount = r.ReadUInt16();
        var submeshCount = r.ReadUInt16();
        stream.Position = header + 24;
        var elementIds = r.ReadUInt16();
        var terrainShadowMeshes = r.ReadByte();
        var flags2 = r.ReadByte();
        stream.Position = header + 56;
        Skip(r, elementIds * 32L);

        var lods = new (ushort MeshIndex, ushort MeshCount)[3];
        for (var i = 0; i < 3; i++)
        {
            lods[i] = (r.ReadUInt16(), r.ReadUInt16());
            Skip(r, 56);
        }
        if ((flags2 & ExtraLods) != 0) Skip(r, 3 * 40);

        var meshes = new (uint IndexCount, ushort SubmeshIndex, ushort SubmeshCount)[meshCount];
        for (var i = 0; i < meshCount; i++)
        {
            Skip(r, 4);                         // vertex count, padding
            var indexCount = r.ReadUInt32();
            Skip(r, 2);                         // material
            meshes[i] = (indexCount, r.ReadUInt16(), r.ReadUInt16());
            Skip(r, 2 + 4 + 12 + 4);            // bone table, start index, vertex buffer offsets, strides and stream count
        }
        Skip(r, attributeCount * 4L + terrainShadowMeshes * 20L);

        var submeshes = new (uint IndexCount, uint Mask)[submeshCount];
        for (var i = 0; i < submeshCount; i++)
        {
            Skip(r, 4);                         // index offset
            submeshes[i] = (r.ReadUInt32(), r.ReadUInt32());
            Skip(r, 4);                         // bone start and count
        }

        var parts = new List<(uint, long)>();
        var lod = Array.Find(lods, l => l.MeshCount > 0);
        for (var mi = (int)lod.MeshIndex; mi < lod.MeshIndex + lod.MeshCount && mi < meshes.Length; mi++)
        {
            var mesh = meshes[mi];
            long inSubs = 0;
            for (var si = (int)mesh.SubmeshIndex; si < mesh.SubmeshIndex + mesh.SubmeshCount && si < submeshes.Length; si++)
            {
                parts.Add((submeshes[si].Mask, submeshes[si].IndexCount / 3));
                inSubs += submeshes[si].IndexCount / 3;
            }
            var rest = mesh.IndexCount / 3 - inSubs;
            if (rest > 0) parts.Add((0u, rest));
        }
        return parts;
    }

    private static void Skip(BinaryReader r, long bytes)
    {
        var s = r.BaseStream;
        if (s.Position + bytes > s.Length) throw new EndOfStreamException("model shorter than its header says");
        s.Position += bytes;
    }
}
