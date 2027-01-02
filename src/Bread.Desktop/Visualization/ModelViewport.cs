namespace Bread.Desktop.Visualization;

using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Bread.Desktop.Rendering;
using SkiaSharp;

/// <summary>
/// Interactive Avalonia model host with orbit/pan/zoom camera controls and ray-based part
/// picking. Renders the bundled OBJ models through a custom software-projected renderer so
/// the visual mapper and controller tester keep real 3D keyboard, mouse and controller views.
/// </summary>
public sealed class ModelViewport : UserControl
{
    private const double FieldOfViewDegrees = 38.0;
    private const double MinPitchDegrees = 8.0;
    private const double MaxPitchDegrees = 86.0;
    private const double OrbitSensitivity = 0.32;
    private const double NearPlane = 0.01;

    private static readonly Cursor ArrowCursor = new(StandardCursorType.Arrow);
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor SizeAllCursor = new(StandardCursorType.SizeAll);

    private static readonly Vector3D FillLightDirection = Normalize(new Vector3D(-0.4, -0.45, -0.8));

    private static readonly ConcurrentBag<SkiaDrawResources> DrawResourcesPool = new();

    private readonly ModelSurface _surface;
    private readonly Border _hoverBadge;
    private readonly TextBlock _hoverText;
    private readonly TextBlock _messageText;
    private readonly Button _resetButton;

    private VisualModel? _model;
    private double _defaultYaw;
    private double _defaultPitch = 58.0;
    private double _yaw;
    private double _pitch = 58.0;
    private double _distance = 4.0;
    private Point3D _target;
    private bool _hasUserView;

    private Vector3D _cameraPosition;
    private Vector3D _look = new(0, 0, -1);
    private Vector3D _right = new(1, 0, 0);
    private Vector3D _up = new(0, 1, 0);
    private Vector3D _keyLightDirection = new(0, -1, -0.5);

    private VisualModelPart? _hoveredPart;
    private bool _leftDown;
    private bool _leftDragging;
    private Point _leftDownPosition;
    private Point _lastMousePosition;
    private MouseButton? _panButton;
    private double _lastLeftPressTimestamp;
    private Point _lastLeftPressPosition;

    public ModelViewport()
    {
        ClipToBounds = true;
        Focusable = false;

        _hoverText = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
        };
        _hoverBadge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xEB, 0x1B, 0x24, 0x33)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x80, 0x7A, 0x8A, 0xA4)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(13),
            Padding = new Thickness(12, 5, 12, 5),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 10, 0, 0),
            IsHitTestVisible = false,
            IsVisible = false,
            Child = _hoverText,
        };

        var hintText = new TextBlock
        {
            Text = "Drag: orbit  \u00b7  Right-drag: pan  \u00b7  Scroll: zoom  \u00b7  Double-click: reset",
            Foreground = new SolidColorBrush(Color.FromRgb(0xDC, 0xE2, 0xEC)),
            FontSize = 11,
            TextAlignment = TextAlignment.Center,
        };
        var hintBar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xD8, 0x1B, 0x24, 0x33)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 5, 10, 5),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 10),
            IsHitTestVisible = false,
            Child = hintText,
        };

        _resetButton = new Button
        {
            Content = "Reset view",
            Foreground = Brushes.White,
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x22, 0x2D, 0x3E)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x80, 0x7A, 0x8A, 0xA4)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 5, 10, 5),
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 10, 10, 0),
            Cursor = HandCursor,
        };
        _resetButton.Click += (_, e) =>
        {
            ResetView();
            e.Handled = true;
        };

        _messageText = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA3)),
            FontSize = 13,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 320,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            IsVisible = false,
        };

        _surface = new ModelSurface(this);
        _surface.SizeChanged += (_, _) =>
        {
            if (_model is null)
            {
                return;
            }

            if (_hasUserView)
            {
                UpdateCamera();
                _surface.InvalidateVisual();
            }
            else
            {
                ResetView();
            }
        };

        var root = new Grid { Background = Brushes.Transparent };
        root.Children.Add(_surface);
        root.Children.Add(_messageText);
        root.Children.Add(hintBar);
        root.Children.Add(_hoverBadge);
        root.Children.Add(_resetButton);
        Content = root;
    }

    /// <summary>Raised when an interactive part is clicked; <see langword="null"/> means empty space.</summary>
    public event Action<VisualModelPart?>? PartClicked;

    /// <summary>Raised when the interactive part under the pointer changes.</summary>
    public event Action<VisualModelPart?>? HoverChanged;

    /// <summary>The model currently displayed, if any.</summary>
    public VisualModel? Model => _model;

    /// <summary>
    /// Displays the given model with the supplied default camera orientation. Passing
    /// <see langword="null"/> clears the scene.
    /// </summary>
    public void SetModel(VisualModel? model, double defaultYawDegrees, double defaultPitchDegrees)
    {
        if (_model is not null)
        {
            foreach (var part in _model.Parts)
            {
                part.Changed -= OnPartChanged;
            }
        }

        _model = model;
        _defaultYaw = defaultYawDegrees;
        _defaultPitch = defaultPitchDegrees;

        if (_model is not null)
        {
            foreach (var part in _model.Parts)
            {
                part.Changed += OnPartChanged;
            }
        }

        SetHoveredPart(null);
        _hasUserView = false;
        ResetView();
    }

    /// <summary>Shows a centered placeholder/error message, or clears it when null/empty.</summary>
    public void SetMessage(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            _messageText.Text = string.Empty;
            _messageText.IsVisible = false;
        }
        else
        {
            _messageText.Text = message;
            _messageText.IsVisible = true;
        }
    }

    /// <summary>Updates the hover badge shown near the top of the viewport.</summary>
    public void SetHoverText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            _hoverBadge.IsVisible = false;
            _hoverText.Text = string.Empty;
            return;
        }

        _hoverText.Text = text;
        _hoverBadge.IsVisible = true;
    }

    /// <summary>Restores the fitted default camera view.</summary>
    public void ResetView()
    {
        if (_model is null)
        {
            UpdateCamera();
            _surface.InvalidateVisual();
            return;
        }

        _target = _model.Center;
        _distance = ComputeFitDistance();
        _yaw = _defaultYaw;
        _pitch = _defaultPitch;
        _hasUserView = false;
        UpdateCamera();
        _surface.InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_model is null)
        {
            return;
        }

        var point = e.GetCurrentPoint(_surface);
        var position = point.Position;

        if (point.Properties.IsLeftButtonPressed)
        {
            var now = Stopwatch.GetTimestamp();
            var elapsed = (now - _lastLeftPressTimestamp) / (double)Stopwatch.Frequency;
            var repeated = elapsed <= 0.4
                && Math.Abs(position.X - _lastLeftPressPosition.X) < 4.0
                && Math.Abs(position.Y - _lastLeftPressPosition.Y) < 4.0;
            if (repeated)
            {
                _lastLeftPressTimestamp = 0;
                ResetView();
                e.Handled = true;
                return;
            }

            _lastLeftPressTimestamp = now;
            _lastLeftPressPosition = position;
            _leftDown = true;
            _leftDragging = false;
            _leftDownPosition = position;
            _lastMousePosition = position;
            e.Pointer.Capture(this);
            e.Handled = true;
        }
        else if (point.Properties.IsRightButtonPressed || point.Properties.IsMiddleButtonPressed)
        {
            _panButton = point.Properties.IsRightButtonPressed ? MouseButton.Right : MouseButton.Middle;
            _lastMousePosition = position;
            e.Pointer.Capture(this);
            UpdateCursor();
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_model is null)
        {
            return;
        }

        var position = e.GetPosition(_surface);

        if (_panButton is not null)
        {
            var deltaX = position.X - _lastMousePosition.X;
            var deltaY = position.Y - _lastMousePosition.Y;
            _lastMousePosition = position;
            PanBy(deltaX, deltaY);
            e.Handled = true;
            return;
        }

        if (_leftDown)
        {
            var deltaX = position.X - _lastMousePosition.X;
            var deltaY = position.Y - _lastMousePosition.Y;
            _lastMousePosition = position;

            if (!_leftDragging)
            {
                var movedX = position.X - _leftDownPosition.X;
                var movedY = position.Y - _leftDownPosition.Y;
                if (Math.Abs(movedX) < 4.0 && Math.Abs(movedY) < 4.0)
                {
                    return;
                }

                _leftDragging = true;
                SetHoveredPart(null);
                UpdateCursor();
            }

            _yaw -= deltaX * OrbitSensitivity;
            _pitch = Math.Clamp(_pitch + (deltaY * OrbitSensitivity), MinPitchDegrees, MaxPitchDegrees);
            _hasUserView = true;
            UpdateCamera();
            _surface.InvalidateVisual();
            e.Handled = true;
            return;
        }

        UpdateHover(position);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        var position = e.GetPosition(_surface);

        if (e.InitialPressMouseButton == MouseButton.Left && _leftDown)
        {
            var wasDragging = _leftDragging;
            _leftDown = false;
            _leftDragging = false;
            if (e.Pointer.Captured == this)
            {
                e.Pointer.Capture(null);
            }

            _lastMousePosition = position;
            if (!wasDragging)
            {
                var hit = HitTestPart(position)?.ResolveTarget();
                PartClicked?.Invoke(hit);
                e.Handled = true;
            }

            UpdateHover(position);
            return;
        }

        if (_panButton is not null && e.InitialPressMouseButton == _panButton.Value)
        {
            _panButton = null;
            if (e.Pointer.Captured == this)
            {
                e.Pointer.Capture(null);
            }

            UpdateHover(position);
            e.Handled = true;
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_panButton is null && !_leftDown)
        {
            SetHoveredPart(null);
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _leftDown = false;
        _leftDragging = false;
        _panButton = null;
        UpdateCursor();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_model is null)
        {
            return;
        }

        var fit = ComputeFitDistance();
        var notches = e.Delta.Y;
        var factor = Math.Pow(0.88, notches);
        _distance = Math.Clamp(_distance * factor, Math.Max(0.2, fit * 0.28), fit * 4.5);
        _hasUserView = true;
        UpdateCamera();
        _surface.InvalidateVisual();
        e.Handled = true;
    }

    private void OnPartChanged() => _surface.InvalidateVisual();

    private void PanBy(double deltaX, double deltaY)
    {
        if ((deltaX * deltaX) + (deltaY * deltaY) < 1e-6)
        {
            return;
        }

        GetCameraBasis(out _, out var right, out var up);
        var viewportHeight = Math.Max(1.0, _surface.Bounds.Height);
        var worldPerPixel = 2.0 * _distance * Math.Tan(FieldOfViewDegrees * Math.PI / 360.0) / viewportHeight;

        _target -= right * (deltaX * worldPerPixel);
        _target += up * (deltaY * worldPerPixel);
        _hasUserView = true;
        UpdateCamera();
        _surface.InvalidateVisual();
    }

    private void UpdateHover(Point position)
    {
        var target = HitTestPart(position)?.ResolveTarget();
        SetHoveredPart(target);
    }

    private void SetHoveredPart(VisualModelPart? part)
    {
        if (ReferenceEquals(_hoveredPart, part))
        {
            UpdateCursor();
            return;
        }

        _hoveredPart = part;
        HoverChanged?.Invoke(part);
        UpdateCursor();
    }

    private void UpdateCursor()
    {
        if (_leftDragging || _panButton is not null)
        {
            Cursor = SizeAllCursor;
        }
        else if (_hoveredPart is not null)
        {
            Cursor = HandCursor;
        }
        else
        {
            Cursor = ArrowCursor;
        }
    }

    private VisualModelPart? HitTestPart(Point position)
    {
        if (_model is null || _surface.Bounds.Width <= 0 || _surface.Bounds.Height <= 0)
        {
            return null;
        }

        var width = _surface.Bounds.Width;
        var height = _surface.Bounds.Height;
        var focal = (height * 0.5) / Math.Tan(FieldOfViewDegrees * Math.PI / 360.0);
        var ndcX = (position.X - (width * 0.5)) / focal;
        var ndcY = -((position.Y - (height * 0.5)) / focal);
        var direction = _look + (_right * ndcX) + (_up * ndcY);
        direction.Normalize();
        var origin = _cameraPosition;

        VisualModelPart? best = null;
        var bestDistance = double.MaxValue;

        foreach (var part in _model.Parts)
        {
            if (!part.IsVisible || part.Geometry.Material is null)
            {
                continue;
            }

            if (!part.FullMatrix.TryInvert(out var inverse))
            {
                continue;
            }

            var localOrigin = inverse.Transform(origin);
            var localDirection = inverse.TransformNormal(direction);
            var mesh = part.Mesh;
            var indices = mesh.TriangleIndices;
            for (var i = 0; i < indices.Length; i += 3)
            {
                var v0 = mesh.Positions[indices[i]];
                var v1 = mesh.Positions[indices[i + 1]];
                var v2 = mesh.Positions[indices[i + 2]];
                if (TryRayTriangle(localOrigin, localDirection, v0, v1, v2, out var distance)
                    && distance < bestDistance)
                {
                    bestDistance = distance;
                    best = part;
                }
            }
        }

        return best;
    }

    private static bool TryRayTriangle(
        Vector3D origin,
        Vector3D direction,
        Point3D v0,
        Point3D v1,
        Point3D v2,
        out double distance)
    {
        distance = 0;
        var edge1 = new Vector3D(v1.X - v0.X, v1.Y - v0.Y, v1.Z - v0.Z);
        var edge2 = new Vector3D(v2.X - v0.X, v2.Y - v0.Y, v2.Z - v0.Z);
        var pvec = Vector3D.CrossProduct(direction, edge2);
        var det = Vector3D.DotProduct(edge1, pvec);
        if (Math.Abs(det) < 1e-10)
        {
            return false;
        }

        var invDet = 1.0 / det;
        var tvec = new Vector3D(origin.X - v0.X, origin.Y - v0.Y, origin.Z - v0.Z);
        var u = Vector3D.DotProduct(tvec, pvec) * invDet;
        if (u < 0.0 || u > 1.0)
        {
            return false;
        }

        var qvec = Vector3D.CrossProduct(tvec, edge1);
        var v = Vector3D.DotProduct(direction, qvec) * invDet;
        if (v < 0.0 || (u + v) > 1.0)
        {
            return false;
        }

        distance = Vector3D.DotProduct(edge2, qvec) * invDet;
        return distance > 0.0;
    }

    private double ComputeFitDistance()
    {
        if (_model is null)
        {
            return 4.0;
        }

        var width = _surface.Bounds.Width > 1.0 ? _surface.Bounds.Width : 600.0;
        var height = _surface.Bounds.Height > 1.0 ? _surface.Bounds.Height : 600.0;
        var aspect = width / height;
        var halfVerticalFov = FieldOfViewDegrees * Math.PI / 360.0;
        var tanHalfVertical = Math.Tan(halfVerticalFov);
        var tanHalfHorizontal = tanHalfVertical * aspect;
        var effectiveHalfFov = Math.Min(halfVerticalFov, Math.Atan(tanHalfHorizontal));
        var fit = _model.Radius / Math.Sin(Math.Max(0.05, effectiveHalfFov));
        return fit * 1.04;
    }

    private void GetCameraBasis(out Vector3D look, out Vector3D right, out Vector3D up)
    {
        var pitchRad = _pitch * Math.PI / 180.0;
        var yawRad = _yaw * Math.PI / 180.0;
        var offsetDirection = new Vector3D(
            Math.Sin(yawRad) * Math.Cos(pitchRad),
            Math.Sin(pitchRad),
            Math.Cos(yawRad) * Math.Cos(pitchRad));
        look = -offsetDirection;

        var worldUp = new Vector3D(0, 1, 0);
        right = Vector3D.CrossProduct(look, worldUp);
        if (right.LengthSquared < 1e-8)
        {
            right = new Vector3D(1, 0, 0);
        }

        right.Normalize();
        up = Vector3D.CrossProduct(right, look);
        up.Normalize();
    }

    private void UpdateCamera()
    {
        if (_model is null)
        {
            return;
        }

        GetCameraBasis(out var look, out var right, out var up);
        var offsetDirection = -look;
        _look = look;
        _right = right;
        _up = up;
        _cameraPosition = _target + (offsetDirection * _distance);

        var keyDirection = look + (right * 0.35) - (up * 0.60);
        keyDirection.Normalize();
        _keyLightDirection = keyDirection;
    }

    private void RenderSurface(DrawingContext context, Rect bounds)
    {
        if (_model is null)
        {
            return;
        }

        var width = bounds.Width;
        var height = bounds.Height;
        if (width <= 0.0 || height <= 0.0)
        {
            return;
        }

        UpdateCamera();

        var focal = (height * 0.5) / Math.Tan(FieldOfViewDegrees * Math.PI / 360.0);
        var centerX = width * 0.5;
        var centerY = height * 0.5;
        var triangles = ArrayPool<SceneTriangle>.Shared.Rent(4096);
        var triangleCount = 0;
        try
        {
            foreach (var part in _model.Parts)
            {
                if (!part.IsVisible)
                {
                    continue;
                }

                var material = part.Geometry.Material;
                if (material is null)
                {
                    continue;
                }

                var mesh = part.Mesh;
                var matrix = part.FullMatrix;
                var indices = mesh.TriangleIndices;
                var positions = mesh.Positions;
                var normals = mesh.Normals;
                var baseColor = material.Color;

                for (var i = 0; i < indices.Length; i += 3)
                {
                    var index0 = indices[i];
                    var index1 = indices[i + 1];
                    var index2 = indices[i + 2];

                    var world0 = matrix.Transform(positions[index0]);
                    var world1 = matrix.Transform(positions[index1]);
                    var world2 = matrix.Transform(positions[index2]);

                    var rel0 = world0 - _cameraPosition;
                    var rel1 = world1 - _cameraPosition;
                    var rel2 = world2 - _cameraPosition;
                    var depth0 = Vector3D.DotProduct(rel0, _look);
                    var depth1 = Vector3D.DotProduct(rel1, _look);
                    var depth2 = Vector3D.DotProduct(rel2, _look);
                    if (depth0 <= NearPlane || depth1 <= NearPlane || depth2 <= NearPlane)
                    {
                        continue;
                    }

                    var sx0 = centerX + (Vector3D.DotProduct(rel0, _right) * focal / depth0);
                    var sy0 = centerY - (Vector3D.DotProduct(rel0, _up) * focal / depth0);
                    var sx1 = centerX + (Vector3D.DotProduct(rel1, _right) * focal / depth1);
                    var sy1 = centerY - (Vector3D.DotProduct(rel1, _up) * focal / depth1);
                    var sx2 = centerX + (Vector3D.DotProduct(rel2, _right) * focal / depth2);
                    var sy2 = centerY - (Vector3D.DotProduct(rel2, _up) * focal / depth2);

                    var minX = Math.Min(sx0, Math.Min(sx1, sx2));
                    var maxX = Math.Max(sx0, Math.Max(sx1, sx2));
                    var minY = Math.Min(sy0, Math.Min(sy1, sy2));
                    var maxY = Math.Max(sy0, Math.Max(sy1, sy2));
                    if (maxX < 0.0 || minX > width || maxY < 0.0 || minY > height)
                    {
                        continue;
                    }

                    var faceNormal = Vector3D.CrossProduct(world1 - world0, world2 - world0);
                    var faceLength = faceNormal.Length;
                    if (faceLength < 1e-12)
                    {
                        continue;
                    }

                    faceNormal = faceNormal / faceLength;
                    var viewDirection = _cameraPosition - (Vector3D)world0;
                    viewDirection.Normalize();
                    if (Vector3D.DotProduct(faceNormal, viewDirection) < 0.0)
                    {
                        faceNormal = new Vector3D(-faceNormal.X, -faceNormal.Y, -faceNormal.Z);
                    }

                    var intensity = 0.0;
                    intensity += ShadeNormal(matrix.TransformNormal(normals[index0]), viewDirection);
                    intensity += ShadeNormal(matrix.TransformNormal(normals[index1]), viewDirection);
                    intensity += ShadeNormal(matrix.TransformNormal(normals[index2]), viewDirection);
                    intensity /= 3.0;

                    var half = (-_keyLightDirection) + viewDirection;
                    half.Normalize();
                    var specular = Math.Pow(Math.Max(0.0, Vector3D.DotProduct(faceNormal, half)), 36.0)
                        * material.SpecularStrength * 1.6;

                    var red = ClampByte((baseColor.R * intensity) + (255.0 * specular));
                    var green = ClampByte((baseColor.G * intensity) + (255.0 * specular));
                    var blue = ClampByte((baseColor.B * intensity) + (255.0 * specular));

                    if (triangleCount == triangles.Length)
                    {
                        var grown = ArrayPool<SceneTriangle>.Shared.Rent(triangles.Length * 2);
                        Array.Copy(triangles, grown, triangleCount);
                        ArrayPool<SceneTriangle>.Shared.Return(triangles);
                        triangles = grown;
                    }

                    triangles[triangleCount++] = new SceneTriangle(
                        sx0, sy0,
                        sx1, sy1,
                        sx2, sy2,
                        (depth0 + depth1 + depth2) / 3.0,
                        new SKColor(red, green, blue));
                }
            }

            Array.Sort(triangles, 0, triangleCount, SceneTriangleComparer.Instance);
            context.Custom(new SceneDrawOperation(
                new Rect(0, 0, width, height),
                triangles,
                triangleCount));
            triangles = null!;
        }
        finally
        {
            if (triangles is not null)
            {
                ArrayPool<SceneTriangle>.Shared.Return(triangles);
            }
        }
    }

    private double ShadeNormal(Vector3D normal, Vector3D viewDirection)
    {
        if (normal.LengthSquared < 1e-20)
        {
            return 0.3;
        }

        normal.Normalize();
        if (Vector3D.DotProduct(normal, viewDirection) < 0.0)
        {
            normal = -normal;
        }

        const double ambient = 0.30;
        var key = Math.Max(0.0, Vector3D.DotProduct(normal, -_keyLightDirection)) * 0.70;
        var fill = Math.Max(0.0, Vector3D.DotProduct(normal, -FillLightDirection)) * 0.20;
        return ambient + key + fill;
    }

    private static byte ClampByte(double value) =>
        (byte)Math.Clamp(Math.Round(value), 0.0, 255.0);

    private static Vector3D Normalize(Vector3D value)
    {
        value.Normalize();
        return value;
    }

    private sealed class ModelSurface : Control
    {
        private readonly ModelViewport _owner;

        public ModelSurface(ModelViewport owner)
        {
            _owner = owner;
            ClipToBounds = true;
            Focusable = false;
        }

        public override void Render(DrawingContext context) =>
            _owner.RenderSurface(context, new Rect(Bounds.Size));
    }

    private readonly record struct SceneTriangle(
        double X0, double Y0,
        double X1, double Y1,
        double X2, double Y2,
        double Depth,
        SKColor Color);

    private sealed class SceneTriangleComparer : IComparer<SceneTriangle>
    {
        public static readonly SceneTriangleComparer Instance = new();

        public int Compare(SceneTriangle left, SceneTriangle right) =>
            right.Depth.CompareTo(left.Depth);
    }

    private sealed class SkiaDrawResources : IDisposable
    {
        public SKPaint Paint { get; } = new()
        {
            Style = SKPaintStyle.Fill,
            IsAntialias = true,
        };

        public SKPath Path { get; } = new();

        public void Dispose()
        {
            Paint.Dispose();
            Path.Dispose();
        }
    }

    private sealed class SceneDrawOperation : ICustomDrawOperation
    {
        private SceneTriangle[]? _triangles;
        private readonly int _count;

        public SceneDrawOperation(Rect bounds, SceneTriangle[] triangles, int count)
        {
            Bounds = bounds;
            _triangles = triangles;
            _count = count;
        }

        public Rect Bounds { get; }

        public void Dispose()
        {
            var triangles = Interlocked.Exchange(ref _triangles, null);
            if (triangles is not null)
            {
                ArrayPool<SceneTriangle>.Shared.Return(triangles);
            }
        }

        public bool HitTest(Point p) => Bounds.Contains(p);

        public bool Equals(ICustomDrawOperation? other) => false;

        public void Render(ImmediateDrawingContext context)
        {
            var triangles = _triangles;
            if (triangles is null || _count == 0)
            {
                return;
            }

            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null)
            {
                return;
            }

            if (!DrawResourcesPool.TryTake(out var resources))
            {
                resources = new SkiaDrawResources();
            }

            try
            {
                using var lease = leaseFeature.Lease();
                RenderDiagnostics.ReportRenderBackend(lease.GrContext is not null);
                var canvas = lease.SkCanvas;
                var paint = resources.Paint;
                var path = resources.Path;
                path.Reset();

                // Triangles are depth-sorted back-to-front, so consecutive triangles with the
                // same shaded colour can share one path without changing the painter order.
                SKColor runColor = default;
                var hasRun = false;
                for (var i = 0; i < _count; i++)
                {
                    var triangle = triangles[i];
                    if (hasRun && triangle.Color != runColor)
                    {
                        paint.Color = runColor;
                        canvas.DrawPath(path, paint);
                        path.Reset();
                    }

                    runColor = triangle.Color;
                    hasRun = true;
                    path.MoveTo((float)triangle.X0, (float)triangle.Y0);
                    path.LineTo((float)triangle.X1, (float)triangle.Y1);
                    path.LineTo((float)triangle.X2, (float)triangle.Y2);
                    path.Close();
                }

                if (hasRun)
                {
                    paint.Color = runColor;
                    canvas.DrawPath(path, paint);
                }

                path.Reset();
            }
            finally
            {
                DrawResourcesPool.Add(resources);
            }
        }
    }
}
