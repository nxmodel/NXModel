using System.IO;
using System.Numerics;

namespace NXModel;

internal sealed record MeshSurface(Vector3[] Positions, (int A, int B, int C)[] Triangles,
    Vector2[] TextureCoordinates, int[] MaterialSlots)
{
    public static bool ValidSize(int vertices, int faces) =>
        vertices is >= 1 and <= 65_536 && faces is >= 1 and <= 60_000;

    public static MeshSurface Read(string file)
    {
        using var reader = new BinaryReader(File.OpenRead(file));
        int vertices = reader.ReadInt32(), faces = reader.ReadInt32();
        if (!ValidSize(vertices, faces) || reader.BaseStream.Length != 8 + 20L * vertices + 16L * faces)
            throw new InvalidDataException("Invalid mesh preview.");
        return Read(reader, vertices, faces);
    }

    public static MeshSurface Read(BinaryReader reader, int vertices, int faces)
    {
        var positions = new Vector3[vertices];
        for (int i = 0; i < vertices; i++)
            positions[i] = new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        var triangles = new (int, int, int)[faces];
        for (int i = 0; i < faces; i++)
            triangles[i] = (reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
        var uv = new Vector2[vertices];
        for (int i = 0; i < vertices; i++)
            uv[i] = new(reader.ReadSingle(), reader.ReadSingle());
        var materials = new int[faces];
        for (int i = 0; i < faces; i++)
            materials[i] = reader.ReadInt32();
        return new(positions, triangles, uv, materials);
    }
}
