using System.Numerics;
using System.Reflection;
using MikuMikuLibrary.Materials;
using MikuMikuLibrary.Objects;

namespace VRoidDiva.Convert;

/// <summary>
/// Makes converted meshes and materials look like the game's own: tangents and the same vertex
/// attributes as the stock character's meshes, and materials based on a stock material so the
/// shader, lighting and blend settings are ones the game's shaders expect.
/// </summary>
public static class MeshFinisher
{
    /// <summary>Per-vertex tangents (xyz) with handedness (w) from positions, normals and UV0.</summary>
    public static void GenerateTangents(Mesh mesh)
    {
        int n = mesh.Positions.Length;
        var tan = new Vector3[n];
        var bitan = new Vector3[n];

        foreach (var subMesh in mesh.SubMeshes)
        {
            var indices = subMesh.Indices;
            for (int t = 0; t + 2 < indices.Length; t += 3)
            {
                uint i0 = indices[t], i1 = indices[t + 1], i2 = indices[t + 2];
                if (i0 >= n || i1 >= n || i2 >= n)
                    continue;

                var e1 = mesh.Positions[i1] - mesh.Positions[i0];
                var e2 = mesh.Positions[i2] - mesh.Positions[i0];
                var d1 = mesh.TexCoords0[i1] - mesh.TexCoords0[i0];
                var d2 = mesh.TexCoords0[i2] - mesh.TexCoords0[i0];
                float det = d1.X * d2.Y - d2.X * d1.Y;
                if (MathF.Abs(det) < 1e-12f)
                    continue;

                float r = 1 / det;
                var sdir = (e1 * d2.Y - e2 * d1.Y) * r;
                var tdir = (e2 * d1.X - e1 * d2.X) * r;
                foreach (uint i in new[] { i0, i1, i2 })
                {
                    tan[i] += sdir;
                    bitan[i] += tdir;
                }
            }
        }

        mesh.Tangents = new Vector4[n];
        for (int i = 0; i < n; i++)
        {
            var normal = mesh.Normals[i];
            var t = tan[i] - normal * Vector3.Dot(normal, tan[i]);
            if (t.LengthSquared() < 1e-12f)
            {
                // No usable UV direction: any direction perpendicular to the normal.
                var axis = MathF.Abs(normal.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
                t = Vector3.Cross(axis, normal);
            }

            t = Vector3.Normalize(t);
            float w = Vector3.Dot(Vector3.Cross(normal, t), bitan[i]) < 0 ? -1 : 1;
            if (!float.IsFinite(t.X) || !float.IsFinite(t.Y) || !float.IsFinite(t.Z))
                t = Vector3.UnitX;
            mesh.Tangents[i] = new Vector4(t, w);
        }
    }

    /// <summary>
    /// Rewrites a triangle list as a triangle strip, the primitive every stock mesh uses: each
    /// triangle is its own strip segment, separated by the 0xFFFF restart index.
    /// </summary>
    public static void ToTriangleStrip(SubMesh subMesh)
    {
        if (subMesh.PrimitiveType != PrimitiveType.Triangles)
            return;

        var indices = subMesh.Indices;
        var strip = new List<uint>(indices.Length / 3 * 4);
        for (int t = 0; t + 2 < indices.Length; t += 3)
        {
            if (strip.Count > 0)
                strip.Add(0xFFFFFFFF); // written as 0xFFFF (strip restart)
            strip.Add(indices[t]);
            strip.Add(indices[t + 1]);
            strip.Add(indices[t + 2]);
        }

        subMesh.Indices = strip.ToArray();
        subMesh.PrimitiveType = PrimitiveType.TriangleStrip;
    }

    /// <summary>Copies the stock sub-mesh's texture coordinate mapping and shadow flags.</summary>
    public static void MatchStockSubMesh(SubMesh subMesh, SubMesh stock)
    {
        if (stock == null)
            return;
        if (stock.TexCoordIndices?.Length == 8)
            subMesh.TexCoordIndices = (byte[])stock.TexCoordIndices.Clone();
        subMesh.Flags = stock.Flags;
    }

    /// <summary>One line describing a sub-mesh's encoding, for comparing ours with the game's.</summary>
    public static string Describe(Mesh mesh, SubMesh subMesh) =>
        $"primitive {subMesh.PrimitiveType}, index format {subMesh.IndexFormat}, {subMesh.Indices.Length} indices " +
        $"(restarts {subMesh.Indices.Count(x => x == 0xFFFFFFFF)}), bones {subMesh.BoneIndices?.Length ?? 0} x{subMesh.BonesPerVertex}, " +
        $"uv map {(subMesh.TexCoordIndices == null ? "-" : string.Join(",", subMesh.TexCoordIndices))}, flags {subMesh.Flags}, " +
        $"mesh flags {mesh.Flags}, {mesh.Positions.Length} vertices, max index {subMesh.Indices.Where(x => x != 0xFFFFFFFF).DefaultIfEmpty().Max()}";

    /// <summary>Adds the optional vertex attributes the stock meshes carry (second UV set, vertex color).</summary>
    public static void MatchStockAttributes(Mesh mesh, Mesh stock)
    {
        if (stock == null)
            return;
        if (stock.TexCoords1 != null && mesh.TexCoords1 == null)
            mesh.TexCoords1 = (Vector2[])mesh.TexCoords0.Clone();
        if (stock.Colors0 != null && mesh.Colors0 == null)
            mesh.Colors0 = Enumerable.Repeat(Vector4.One, mesh.Positions.Length).ToArray();
    }

    /// <summary>
    /// Copies a stock material's shader, lighting and blend settings, keeping the converted
    /// material's name, color texture, transparency and double-sidedness.
    /// </summary>
    public static Material FromStock(Material stock, Material converted)
    {
        if (stock == null)
            return converted;

        var material = new Material();
        CopyProperties(stock, material);
        material.Name = converted.Name;

        // Only the color texture is provided; maps the stock material used are dropped.
        for (int i = 0; i < material.MaterialTextures.Length; i++)
            material.MaterialTextures[i] = new MaterialTexture();

        var colorSlot = stock.MaterialTextures.FirstOrDefault(x => x.Type == MaterialTextureType.Color && x.TextureId != 0xFFFFFFFF);
        var ours = converted.MaterialTextures[0];
        if (ours.TextureId != 0xFFFFFFFF)
        {
            var slot = new MaterialTexture();
            if (colorSlot != null)
                CopyProperties(colorSlot, slot);
            else
                CopyProperties(ours, slot);
            slot.Type = MaterialTextureType.Color;
            slot.TextureId = ours.TextureId;
            // Some stock slots ignore the texture's alpha (Rin's skin); the avatar's textures need
            // it for cutouts such as eyebrows and lashes.
            slot.IgnoreAlpha = ours.IgnoreAlpha;
            slot.AlphaBlend = ours.AlphaBlend;
            material.MaterialTextures[0] = slot;
        }

        material.Flags = converted.Flags; // color (+ alpha) only
        material.BumpMapType = BumpMapType.None;
        material.Diffuse = converted.Diffuse;
        material.DoubleSided = converted.DoubleSided;
        material.PunchThrough = converted.PunchThrough;
        material.AlphaTexture = converted.AlphaTexture;
        material.AlphaMaterial = converted.AlphaMaterial;
        if (converted.AlphaTexture || converted.AlphaMaterial)
        {
            material.SrcBlendFactor = BlendFactor.SrcAlpha;
            material.DstBlendFactor = BlendFactor.InverseSrcAlpha;
        }

        material.SortMaterialTextures();
        return material;
    }

    /// <summary>A full copy of a material, texture slots included.</summary>
    public static Material Clone(Material source)
    {
        var material = new Material();
        CopyProperties(source, material);
        for (int i = 0; i < material.MaterialTextures.Length; i++)
        {
            var slot = new MaterialTexture();
            CopyProperties(source.MaterialTextures[i], slot);
            material.MaterialTextures[i] = slot;
        }
        return material;
    }

    private static void CopyProperties(object from, object to)
    {
        foreach (var property in from.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.CanRead && property.CanWrite && property.GetIndexParameters().Length == 0)
                property.SetValue(to, property.GetValue(from));
        }
    }
}
