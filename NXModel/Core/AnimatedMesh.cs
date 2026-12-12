using System.IO;
using System.Numerics;

namespace NXModel;

internal sealed class AnimatedMesh
{
    private readonly SkinWeights[] _weights;
    private readonly Matrix4x4[] _poses;
    private readonly int _bones;
    private readonly int _frames;

    public MeshSurface Surface { get; }
    public double Duration { get; }

    private AnimatedMesh(string file)
    {
        using var reader = new BinaryReader(File.OpenRead(file));
        int vertices = reader.ReadInt32(), faces = reader.ReadInt32();
        _frames = reader.ReadInt32();
        _bones = reader.ReadInt32();
        Duration = reader.ReadSingle();
        if (!MeshSurface.ValidSize(vertices, faces)
            || _frames < 1 || _bones is < 2 or > 4097 || _frames * (long)_bones > 700_000
            || !double.IsFinite(Duration) || Duration < 0
            || reader.BaseStream.Length != 20 + 44L * vertices + 16L * faces + 48L * _frames * _bones)
            throw new InvalidDataException("Invalid animated mesh preview.");

        Surface = MeshSurface.Read(reader, vertices, faces);

        var joints = new ushort[vertices * 4];
        for (int i = 0; i < joints.Length; i++)
            joints[i] = reader.ReadUInt16();
        _weights = new SkinWeights[vertices];
        for (int i = 0; i < vertices; i++)
        {
            int j = i * 4;
            _weights[i] = new(joints[j], joints[j + 1], joints[j + 2], joints[j + 3],
                reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        }

        _poses = new Matrix4x4[_frames * _bones];
        for (int i = 0; i < _poses.Length; i++)
        {
            // The codec writes column-vector affine transforms, one row at a time.
            float m11 = reader.ReadSingle(), m21 = reader.ReadSingle(), m31 = reader.ReadSingle(), m41 = reader.ReadSingle();
            float m12 = reader.ReadSingle(), m22 = reader.ReadSingle(), m32 = reader.ReadSingle(), m42 = reader.ReadSingle();
            float m13 = reader.ReadSingle(), m23 = reader.ReadSingle(), m33 = reader.ReadSingle(), m43 = reader.ReadSingle();
            _poses[i] = new(m11, m12, m13, 0, m21, m22, m23, 0, m31, m32, m33, 0, m41, m42, m43, 1);
        }
    }

    public static AnimatedMesh Read(string file) => new(file);

    public void Sample(double seconds, Span<Vector3> positions)
    {
        int frame = Duration > 0 ? (int)Math.Round(Math.Clamp(seconds / Duration, 0, 1) * (_frames - 1)) : 0;
        var pose = _poses.AsSpan(frame * _bones, _bones);
        var vertices = Surface.Positions;
        for (int i = 0; i < vertices.Length; i++)
        {
            var skin = _weights[i];
            var vertex = vertices[i];
            positions[i] = Vector3.Transform(vertex, pose[skin.A]) * skin.WeightA
                + Vector3.Transform(vertex, pose[skin.B]) * skin.WeightB
                + Vector3.Transform(vertex, pose[skin.C]) * skin.WeightC
                + Vector3.Transform(vertex, pose[skin.D]) * skin.WeightD;
        }
    }

    private readonly record struct SkinWeights(ushort A, ushort B, ushort C, ushort D,
        float WeightA, float WeightB, float WeightC, float WeightD);
}
