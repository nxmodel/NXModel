using System.Globalization;
using System.IO;
using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Media.Imaging;

namespace NXModel;

public sealed class MeshPreview : Grid
{
    private Point3D[] _vertices = [];
    private (int A, int B, int C)[] _triangles = [];
    private Point? _pointer;
    private double _yaw, _pitch, _zoom;
    private AnimatedMesh? _animation;
    private MeshSurface? _geometry;
    private Vector3[] _posed = [];
    private Point3D _origin;
    private double _radius;
    private Viewport3D? _surface;
    private readonly Dictionary<int, GeometryModel3D> _materials = [];

    public void Reset()
    {
        _animation = null;
        ClearSurface();
        _posed = [];
        _vertices = [];
        _triangles = [];
        InvalidateVisual();
    }

    public void Open(string path)
    {
        _animation = null;
        ClearSurface();
        var points = new List<Point3D>();
        var triangles = new List<(int, int, int)>();
        foreach (var line in File.ReadLines(path))
        {
            if (!line.StartsWith("v ") && !line.StartsWith("f ")) continue;
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4) continue;
            if (parts[0] == "v")
                points.Add(new(Parse(parts[1]), Parse(parts[2]), Parse(parts[3])));
            else
                triangles.Add((Vertex(parts[1]), Vertex(parts[2]), Vertex(parts[3])));
        }
        if (points.Count == 0 || triangles.Count == 0) return;
        Frame(points);
        _vertices = points.Select(point => (Point3D)((point - _origin) / _radius)).ToArray();
        // Keep large meshes interactive by sampling faces for the wireframe.
        var stride = Math.Max(1, (triangles.Count + 5999) / 6000);
        _triangles = triangles.Where((face, i) => i % stride == 0
            && Valid(face.Item1) && Valid(face.Item2) && Valid(face.Item3)).ToArray();
        InvalidateVisual();

        bool Valid(int index) => (uint)index < (uint)_vertices.Length;
        static int Vertex(string item) => int.Parse(item.Split('/')[0], CultureInfo.InvariantCulture) - 1;
        static double Parse(string item) => double.Parse(item, CultureInfo.InvariantCulture);
    }

    internal void Open(AnimatedMesh mesh)
    {
        bool firstModel = _animation is null;
        OpenGeometry(mesh.Surface, firstModel);
        _animation = mesh;
        _posed = new Vector3[mesh.Surface.Positions.Length];
        Seek(0);
    }

    internal void Open(MeshSurface mesh)
    {
        _animation = null;
        OpenGeometry(mesh, resetCamera: true);
    }

    private void ClearSurface()
    {
        _geometry = null;
        if (_surface is not null)
        {
            Children.Remove(_surface);
            _surface = null;
            _materials.Clear();
        }
    }

    private void OpenGeometry(MeshSurface mesh, bool resetCamera)
    {
        ClearSurface();
        _geometry = mesh;
        var points = mesh.Positions.Select(point => new Point3D(point.X, point.Y, point.Z)).ToArray();
        Frame(points, resetCamera);
        int stride = Math.Max(1, (mesh.Triangles.Length + 5999) / 6000);
        _triangles = mesh.Triangles.Where((_, i) => i % stride == 0).ToArray();
        _vertices = points.Select(point => (Point3D)((point - _origin) / _radius)).ToArray();
        InvalidateVisual();
    }

    internal void SetTextures(IReadOnlyDictionary<int, BitmapSource> textures)
    {
        if (textures.Count == 0)
        {
            if (_surface is not null) _surface.Visibility = Visibility.Collapsed;
            InvalidateVisual();
            return;
        }
        if (_geometry is not { } mesh) return;
        if (_surface is null)
        {
            var group = new Model3DGroup();
            group.Children.Add(new AmbientLight(Colors.White));
            var uv = new PointCollection(mesh.TextureCoordinates.Select(point => new Point(point.X, point.Y)));
            uv.Freeze();
            foreach (var faces in Enumerable.Range(0, mesh.Triangles.Length).GroupBy(i => mesh.MaterialSlots[i]))
            {
                var indices = new Int32Collection(faces.SelectMany(i =>
                {
                    var (a, b, c) = mesh.Triangles[i];
                    return new[] { a, b, c };
                }));
                indices.Freeze();
                var model = new GeometryModel3D { Geometry = new MeshGeometry3D { TriangleIndices = indices, TextureCoordinates = uv } };
                _materials.Add(faces.Key, model);
                group.Children.Add(model);
            }
            _surface = new Viewport3D { IsHitTestVisible = false, Camera = new OrthographicCamera(new Point3D(0, 0, 5),
                new Vector3D(0, 0, -1), new Vector3D(0, 1, 0), 2) };
            _surface.Children.Add(new ModelVisual3D { Content = group });
            Children.Add(_surface);
        }
        foreach (var (slot, model) in _materials)
        {
            Brush brush = textures.TryGetValue(slot, out var image) ? new ImageBrush(image) { TileMode = TileMode.Tile }
                : Brushes.DarkGray;
            var material = new DiffuseMaterial(brush);
            material.Freeze();
            model.Material = model.BackMaterial = material;
        }
        _surface.Visibility = Visibility.Visible;
        UpdateSurface();
        InvalidateVisual();
    }

    private void UpdateSurface()
    {
        if (_surface?.Visibility != Visibility.Visible) return;
        var points = new Point3DCollection(_vertices);
        points.Freeze();
        foreach (var model in _materials.Values)
            ((MeshGeometry3D)model.Geometry).Positions = points;
    }

    internal void Seek(double seconds)
    {
        if (_animation is null) return;
        _animation.Sample(seconds, _posed);
        for (int i = 0; i < _posed.Length; i++)
        {
            var point = _posed[i];
            _vertices[i] = (Point3D)((new Point3D(point.X, point.Y, point.Z) - _origin) / _radius);
        }
        UpdateSurface();
        InvalidateVisual();
    }

    private void Frame(IReadOnlyCollection<Point3D> points, bool resetCamera = true)
    {
        _origin = new((points.Max(p => p.X) + points.Min(p => p.X)) / 2,
            (points.Max(p => p.Y) + points.Min(p => p.Y)) / 2,
            (points.Max(p => p.Z) + points.Min(p => p.Z)) / 2);
        _radius = Math.Max(1e-8, points.Max(point => (point - _origin).Length));
        if (resetCamera) ResetCamera();
    }

    internal void ResetCamera()
    {
        _yaw = .35;
        _pitch = -.22;
        _zoom = 1;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle((Brush)FindResource("Ground"), null, new Rect(RenderSize));
        if (_triangles.Length == 0) return;
        double cy = Math.Cos(_yaw), sy = Math.Sin(_yaw), cp = Math.Cos(_pitch), sp = Math.Sin(_pitch);
        var scale = Math.Min(ActualWidth, ActualHeight) * .43 * _zoom;
        if (_surface?.Visibility == Visibility.Visible && _surface.Camera is OrthographicCamera camera)
        {
            var normal = new Vector3D(-sy * cp, sp, cy * cp);
            camera.Position = (Point3D)(5 * normal);
            camera.LookDirection = -normal;
            camera.UpDirection = new(sy * sp, cp, -cy * sp);
            camera.Width = Math.Max(.01, ActualWidth / Math.Max(1, scale));
            return;
        }
        var points = _vertices.Select(v => new Point(
            ActualWidth / 2 + scale * (v.X * cy + v.Z * sy),
            ActualHeight / 2 - scale * (v.Y * cp - (-v.X * sy + v.Z * cy) * sp))).ToArray();
        var wireframe = new StreamGeometry();
        using (var shape = wireframe.Open())
        {
            foreach (var (a, b, c) in _triangles)
            {
                shape.BeginFigure(points[a], false, true);
                shape.LineTo(points[b], true, false);
                shape.LineTo(points[c], true, false);
            }
        }
        dc.DrawGeometry(null, Wire, wireframe);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        _pointer = e.GetPosition(this);
        CaptureMouse();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        _pointer = null;
        ReleaseMouseCapture();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e) => _pointer = null;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_pointer is not { } previous) return;
        var point = e.GetPosition(this);
        _yaw += (point.X - previous.X) * .012;
        _pitch += (point.Y - previous.Y) * .012;
        _pointer = point;
        InvalidateVisual();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        _zoom = Math.Clamp(_zoom * Math.Pow(1.12, e.Delta / 120d), .35, 4);
        InvalidateVisual();
    }


    private static readonly Pen Wire = new(new SolidColorBrush(Color.FromArgb(185, 72, 160, 199)), .75);
}
