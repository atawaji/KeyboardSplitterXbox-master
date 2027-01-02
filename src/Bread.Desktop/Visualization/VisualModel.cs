namespace Bread.Desktop.Visualization;

using System.Collections.Concurrent;
using System.IO;
using Avalonia.Media;

/// <summary>
/// Visual states that can be applied to an interactive model part.
/// </summary>
public enum PartVisualState
{
    Normal,
    Hover,
    Mapped,
    Selected,
    Pressed,
}

/// <summary>Simple lit material used by the software model renderer.</summary>
public sealed class Material
{
    public Material(Color color, double specularStrength)
    {
        Color = color;
        SpecularStrength = specularStrength;
    }

    public Color Color { get; }

    public double SpecularStrength { get; }
}

/// <summary>Geometry surface exposed by each <see cref="VisualModelPart"/>.</summary>
public sealed class ModelGeometry
{
    public Material? Material { get; set; }

    public Material? BackMaterial { get; set; }

    public Transform3D? Transform { get; set; }
}

/// <summary>
/// A single renderable mesh from a <see cref="VisualModel"/>, including its materials,
/// hierarchical transform and press/trigger animation hooks.
/// </summary>
public sealed class VisualModelPart
{
    private readonly Dictionary<PartVisualState, Material> _materials;
    private readonly List<VisualModelPart> _children = new();
    private readonly Matrix3D _localStaticMatrix;
    private Vector3D _travelOffset;
    private double _pressAngle;
    private double _stickX;
    private double _stickY;
    private Matrix3D _fullMatrix = Matrix3D.Identity;
    private bool _isVisible = true;

    internal VisualModelPart(ModelPartInfo info, ObjMesh mesh, Color baseColor, double specularStrength)
    {
        Info = info;
        Mesh = mesh;
        IsLegend = false;
        VisualState = (PartVisualState)(-1);

        _materials = BuildMaterials(baseColor, specularStrength);
        Geometry = new ModelGeometry
        {
            Material = _materials[PartVisualState.Normal],
            BackMaterial = _materials[PartVisualState.Normal],
        };
        VisualState = PartVisualState.Normal;

        _localStaticMatrix = BuildLocalStaticTransform(info);
        MeshBounds = mesh.Bounds;
    }

    /// <summary>Raised when the part's visual state, visibility or press transform changes.</summary>
    public event Action? Changed;

    /// <summary>Metadata from the model manifest.</summary>
    public ModelPartInfo Info { get; }

    /// <summary>The renderable geometry description for this part.</summary>
    public ModelGeometry Geometry { get; }

    /// <summary>Parent part, or <see langword="null"/> for top-level parts.</summary>
    public VisualModelPart? Parent { get; internal set; }

    /// <summary>Application-defined payload set by views (for example a control id or key).</summary>
    public object? Tag { get; set; }

    /// <summary>
    /// Legend geometry (such as keyboard glyph meshes) that follows its parent's motion and
    /// highlights but keeps its own neutral color so the legend stays legible.
    /// </summary>
    public bool IsLegend { get; internal set; }

    /// <summary>Current material state.</summary>
    public PartVisualState VisualState { get; private set; }

    /// <summary>
    /// Whether the part renders and can be picked. Hidden parts keep their state so they reappear
    /// correctly when the user unhides the control in the mouse layout correction UI.
    /// </summary>
    public bool IsVisible => _isVisible;

    internal ObjMesh Mesh { get; }

    internal List<VisualModelPart> Descendants { get; } = new();

    internal Matrix3D WorldStaticMatrix { get; private set; } = Matrix3D.Identity;

    internal Matrix3D FullMatrix => _fullMatrix;

    internal Rect3D MeshBounds { get; }

    /// <summary>
    /// Climbs the parent chain until a part carrying a view-assigned <see cref="Tag"/> is
    /// found. This makes child meshes (legends, stick shafts, touch points) select the same
    /// control as their interactive ancestor.
    /// </summary>
    public VisualModelPart? ResolveTarget()
    {
        for (var part = this; part is not null; part = part.Parent)
        {
            if (part.Tag is not null)
            {
                return part;
            }
        }

        return null;
    }

    /// <summary>
    /// Applies a highlight state to this part and to untagged, non-legend descendants so that
    /// composite controls (stick ring plus shaft, touchpad plus touch points) highlight as one.
    /// </summary>
    public void SetState(PartVisualState state)
    {
        ApplyState(state);
        foreach (var descendant in Descendants)
        {
            if (descendant.Tag is null && !descendant.IsLegend)
            {
                descendant.ApplyState(state);
            }
        }
    }

    /// <summary>Applies a press amount in the range 0..1 (travel for buttons, rotation for triggers).</summary>
    public void SetPress(double amount)
    {
        amount = Math.Clamp(amount, 0.0, 1.0);
        _travelOffset = new Vector3D(
            Info.Travel.X * amount,
            Info.Travel.Y * amount,
            Info.Travel.Z * amount);

        if (Info.TriggerMax > 0.0)
        {
            _pressAngle = -Info.TriggerMax * (180.0 / Math.PI) * amount;
        }

        RefreshTransforms(new HashSet<VisualModelPart>());
        Changed?.Invoke();
    }

    /// <summary>
    /// Tilts a stick pivot part by a normalized 2D deflection vector (each axis -1..1).
    /// Child parts (shaft, cap) inherit the rotation through the transform hierarchy.
    /// </summary>
    public void SetStick(double x, double y)
    {
        x = Math.Clamp(x, -1.0, 1.0);
        y = Math.Clamp(y, -1.0, 1.0);
        if (_stickX == x && _stickY == y)
        {
            return;
        }

        _stickX = x;
        _stickY = y;
        RefreshTransforms(new HashSet<VisualModelPart>());
        Changed?.Invoke();
    }

    /// <summary>Shows or hides the part's geometry in the scene.</summary>
    public void SetVisible(bool visible)
    {
        if (_isVisible == visible)
        {
            return;
        }

        _isVisible = visible;
        ApplyMaterial();
    }

    internal void AddChild(VisualModelPart child) => _children.Add(child);

    internal void RefreshTransforms(HashSet<VisualModelPart> visiting)
    {
        if (!visiting.Add(this))
        {
            return;
        }

        var parentWorldStatic = Parent?.WorldStaticMatrix ?? Matrix3D.Identity;
        var parentFull = Parent?.FullMatrix ?? Matrix3D.Identity;
        WorldStaticMatrix = Matrix3D.Multiply(parentWorldStatic, _localStaticMatrix);
        _fullMatrix = Matrix3D.Multiply(
            Matrix3D.Multiply(parentFull, _localStaticMatrix),
            BuildDynamicMatrix());
        Geometry.Transform = new Transform3D(_fullMatrix);

        foreach (var child in _children)
        {
            child.RefreshTransforms(visiting);
        }

        visiting.Remove(this);
    }

    private Matrix3D BuildDynamicMatrix()
    {
        var matrix = Matrix3D.Translation(_travelOffset.X, _travelOffset.Y, _travelOffset.Z);
        if (Info.TriggerMax > 0.0)
        {
            matrix = Matrix3D.Multiply(matrix, Matrix3D.RotationX(_pressAngle));
        }

        if ((_stickX != 0.0 || _stickY != 0.0) && Info.StickMax > 0.0)
        {
            var maxDegrees = Info.StickMax * (180.0 / Math.PI);
            // Positive Y pushes the stick toward the top of the controller (-Z); positive X
            // pushes it to the right (+X). RotationX(+deg) tips toward +Z and RotationZ(+deg)
            // tips toward -X, so both angles are negated.
            var tilt = Matrix3D.Multiply(
                Matrix3D.RotationX(-_stickY * maxDegrees),
                Matrix3D.RotationZ(-_stickX * maxDegrees));
            matrix = Matrix3D.Multiply(matrix, tilt);
        }

        return matrix;
    }

    private void ApplyState(PartVisualState state)
    {
        if (VisualState == state)
        {
            return;
        }

        VisualState = state;
        ApplyMaterial();
    }

    private void ApplyMaterial()
    {
        if (!_isVisible)
        {
            Geometry.Material = null;
            Geometry.BackMaterial = null;
            Changed?.Invoke();
            return;
        }

        var material = _materials[VisualState];
        Geometry.Material = material;
        Geometry.BackMaterial = material;
        Changed?.Invoke();
    }

    private static Matrix3D BuildLocalStaticTransform(ModelPartInfo info)
    {
        var hasRotation = info.Rotation.X != 0.0 || info.Rotation.Y != 0.0 || info.Rotation.Z != 0.0;
        var hasPivot = info.PivotOffset.LengthSquared > 0.0;
        if (!hasRotation && !hasPivot)
        {
            return Matrix3D.Translation(info.Position.X, info.Position.Y, info.Position.Z);
        }

        var matrix = Matrix3D.Identity;
        if (hasPivot)
        {
            matrix = Matrix3D.Multiply(
                matrix,
                Matrix3D.Translation(-info.PivotOffset.X, -info.PivotOffset.Y, -info.PivotOffset.Z));
        }

        if (info.Rotation.X != 0.0)
        {
            matrix = Matrix3D.Multiply(matrix, Matrix3D.RotationX(info.Rotation.X));
        }

        if (info.Rotation.Y != 0.0)
        {
            matrix = Matrix3D.Multiply(matrix, Matrix3D.RotationY(info.Rotation.Y));
        }

        if (info.Rotation.Z != 0.0)
        {
            matrix = Matrix3D.Multiply(matrix, Matrix3D.RotationZ(info.Rotation.Z));
        }

        return Matrix3D.Multiply(
            matrix,
            Matrix3D.Translation(
                info.PivotOffset.X + info.Position.X,
                info.PivotOffset.Y + info.Position.Y,
                info.PivotOffset.Z + info.Position.Z));
    }

    private static Dictionary<PartVisualState, Material> BuildMaterials(Color baseColor, double specularStrength)
    {
        var accent = Color.FromRgb(0x2E, 0x86, 0xFF);
        var press = Color.FromRgb(0xFF, 0x8A, 0x1F);
        var mapped = Color.FromRgb(0x2F, 0xC4, 0x86);
        var hover = Color.FromRgb(0xB8, 0xDC, 0xFF);

        return new Dictionary<PartVisualState, Material>
        {
            [PartVisualState.Normal] = CreateMaterial(baseColor, specularStrength),
            [PartVisualState.Hover] = CreateMaterial(Blend(baseColor, hover, 0.42), specularStrength),
            [PartVisualState.Mapped] = CreateMaterial(Blend(baseColor, mapped, 0.55), specularStrength),
            [PartVisualState.Selected] = CreateMaterial(Blend(accent, baseColor, 0.08), specularStrength),
            [PartVisualState.Pressed] = CreateMaterial(Blend(press, baseColor, 0.08), specularStrength),
        };
    }

    internal static Material CreateMaterial(Color color, double specularStrength) =>
        new(color, Math.Clamp(specularStrength, 0.0, 0.6));

    internal static Color Blend(Color from, Color to, double amount)
    {
        amount = Math.Clamp(amount, 0.0, 1.0);
        return Color.FromRgb(
            Lerp(from.R, to.R, amount),
            Lerp(from.G, to.G, amount),
            Lerp(from.B, to.B, amount));
    }

    internal static Color Scale(Color color, double factor)
    {
        factor = Math.Clamp(factor, 0.0, 1.0);
        return Color.FromRgb(
            (byte)Math.Round(color.R * factor),
            (byte)Math.Round(color.G * factor),
            (byte)Math.Round(color.B * factor));
    }

    private static byte Lerp(byte a, byte b, double t) =>
        (byte)Math.Round(a + ((b - a) * t));
}

/// <summary>
/// A complete 3D model built from a folder of OBJ meshes and its <c>info.json</c> manifest.
/// </summary>
public sealed class VisualModel
{
    private static readonly ConcurrentDictionary<string, Lazy<ModelAsset>> Cache = new(StringComparer.OrdinalIgnoreCase);

    private VisualModel(
        string directory,
        IReadOnlyList<VisualModelPart> parts,
        Rect3D bounds)
    {
        DirectoryPath = directory;
        Parts = parts;
        Bounds = bounds;

        if (bounds.IsEmpty)
        {
            Center = new Point3D(0, 0, 0);
            Radius = 1.0;
        }
        else
        {
            Center = new Point3D(
                bounds.X + (bounds.SizeX / 2.0),
                bounds.Y + (bounds.SizeY / 2.0),
                bounds.Z + (bounds.SizeZ / 2.0));
            Radius = Math.Max(0.25, new Vector3D(bounds.SizeX, bounds.SizeY, bounds.SizeZ).Length / 2.0);
        }
    }

    public string DirectoryPath { get; }

    public IReadOnlyList<VisualModelPart> Parts { get; }

    public Rect3D Bounds { get; }

    public Point3D Center { get; }

    public double Radius { get; }

    /// <summary>
    /// Loads (or returns the cached parsed asset for) the model in the given folder. The
    /// returned scene objects are fresh, so callers may freely assign tags and highlight states.
    /// </summary>
    public static VisualModel Load(string directory)
    {
        var fullPath = Path.GetFullPath(directory);
        var asset = Cache.GetOrAdd(fullPath, path => new Lazy<ModelAsset>(
            () => ModelAsset.Load(path),
            LazyThreadSafetyMode.ExecutionAndPublication)).Value;

        var parts = new List<VisualModelPart>();
        var partsByIndex = new Dictionary<int, VisualModelPart>();

        foreach (var partInfo in asset.Info.Parts)
        {
            if (!partInfo.Visible)
            {
                continue;
            }

            var mesh = partInfo.Index >= 0 && partInfo.Index < asset.Meshes.Length
                ? asset.Meshes[partInfo.Index]
                : null;
            if (mesh is null || mesh.TriangleCount == 0)
            {
                continue;
            }

            var baseColor = partInfo.Color;
            if (partInfo.FileName.Contains("base", StringComparison.OrdinalIgnoreCase) &&
                !partInfo.FileName.Contains("text", StringComparison.OrdinalIgnoreCase))
            {
                baseColor = VisualModelPart.Scale(baseColor, 0.58);
            }

            var specular = Math.Clamp(partInfo.Specular * 2.2, 0.08, 0.55);
            if (mesh.Positions.Length == 0)
            {
                continue;
            }

            var part = new VisualModelPart(partInfo, mesh, baseColor, partInfo.Specular > 0 ? specular : 0.08);
            parts.Add(part);
            partsByIndex[partInfo.Index] = part;
        }

        // Link parents (children can appear before their parent in the manifest).
        foreach (var part in parts)
        {
            if (part.Info.ParentIndex >= 0 && partsByIndex.TryGetValue(part.Info.ParentIndex, out var parent))
            {
                part.Parent = parent;
                parent.AddChild(part);
                if (parent.Info.InputBinding.StartsWith("keyboard:", StringComparison.OrdinalIgnoreCase) &&
                    part.Info.FileName.Contains("text", StringComparison.OrdinalIgnoreCase))
                {
                    part.IsLegend = true;
                }
            }
        }

        foreach (var part in parts)
        {
            var ancestor = part.Parent;
            var guard = 0;
            while (ancestor is not null && guard++ < 32)
            {
                ancestor.Descendants.Add(part);
                ancestor = ancestor.Parent;
            }
        }

        var visiting = new HashSet<VisualModelPart>();
        foreach (var part in parts)
        {
            if (part.Parent is null)
            {
                part.RefreshTransforms(visiting);
            }
        }

        var bounds = Rect3D.Empty;
        foreach (var part in parts)
        {
            if (part.MeshBounds.IsEmpty)
            {
                continue;
            }

            var transformed = TransformBounds(part.MeshBounds, part.WorldStaticMatrix);
            bounds = bounds.IsEmpty ? transformed : Rect3D.Union(bounds, transformed);
        }

        return new VisualModel(fullPath, parts, bounds);
    }

    private static Rect3D TransformBounds(Rect3D rect, Matrix3D matrix)
    {
        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;

        var xs = new[] { rect.X, rect.X + rect.SizeX };
        var ys = new[] { rect.Y, rect.Y + rect.SizeY };
        var zs = new[] { rect.Z, rect.Z + rect.SizeZ };

        foreach (var x in xs)
        {
            foreach (var y in ys)
            {
                foreach (var z in zs)
                {
                    var transformed = matrix.Transform(new Point3D(x, y, z));
                    minX = Math.Min(minX, transformed.X);
                    minY = Math.Min(minY, transformed.Y);
                    minZ = Math.Min(minZ, transformed.Z);
                    maxX = Math.Max(maxX, transformed.X);
                    maxY = Math.Max(maxY, transformed.Y);
                    maxZ = Math.Max(maxZ, transformed.Z);
                }
            }
        }

        return new Rect3D(minX, minY, minZ, maxX - minX, maxY - minY, maxZ - minZ);
    }

    private sealed class ModelAsset
    {
        private ModelAsset(ModelInfo info, ObjMesh?[] meshes)
        {
            Info = info;
            Meshes = meshes;
        }

        public ModelInfo Info { get; }

        public ObjMesh?[] Meshes { get; }

        public static ModelAsset Load(string directory)
        {
            var info = ModelInfo.Load(Path.Combine(directory, "info.json"));
            var meshes = new ObjMesh?[info.Parts.Count];
            foreach (var part in info.Parts)
            {
                if (part.Index < 0 || part.Index >= meshes.Length || string.IsNullOrEmpty(part.FileName))
                {
                    continue;
                }

                var path = Path.Combine(directory, part.FileName);
                if (File.Exists(path))
                {
                    meshes[part.Index] = ObjLoader.Load(path);
                }
            }

            return new ModelAsset(info, meshes);
        }
    }
}
