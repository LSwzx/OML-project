// Source: https://github.com/mokkignomov-design/WPF-Minecraft-Skin-Viewer
// Adapted from: TestSolution/SkinView.cs and TestSolution/ManagedSkinRenderer.cs
// License: MIT (see THIRD_PARTY_NOTICES.md)
//
// Managed CPU renderer integration authored by GitHub Copilot for this PR.

using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace OML.Desktop.Controls;

/// <summary>Режим отрисовки превью скина.</summary>
public enum SkinRendererMode
{
    /// <summary>Программная растеризация на CPU с per-pixel depth buffer.</summary>
    Managed,

    /// <summary>Стандартный WPF Viewport3D для более отзывчивого ручного вращения.</summary>
    WpfViewport3D
}

/// <summary>WPF-контрол для интерактивного отображения Minecraft-скина.</summary>
public class SkinView : Control
{
    private readonly Viewport3D _viewport;
    private readonly Image _display;
    private readonly Model3DGroup _modelGroup;
    private readonly ManagedSkinRenderer _renderer = new();
    private readonly QuaternionRotation3D _yRotation;
    private readonly QuaternionRotation3D _xRotation;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private TimeSpan _lastFrameTime;
    private TimeSpan _lastInteractionTime;
    private bool _renderingSubscribed;
    private bool _pendingManagedFrame;
    private WriteableBitmap? _frame;
    private byte[] _pixelBuffer = Array.Empty<byte>();
    private double _currentAngleX;
    private double _currentAngleY;

    private const double DefaultRotationSpeed = 25;
    private const double DefaultMaximumVerticalAngle = 70;
    private const double DefaultMouseSensitivity = 1;

    public static readonly DependencyProperty AutoRotateProperty = DependencyProperty.Register(
        nameof(AutoRotate), typeof(bool), typeof(SkinView),
        new PropertyMetadata(true, (d, e) => ((SkinView)d).UpdateRenderingSubscription()));

    /// <summary>Получает или задаёт, включено ли автоматическое вращение.</summary>
    public bool AutoRotate { get => (bool)GetValue(AutoRotateProperty); set => SetValue(AutoRotateProperty, value); }

    public static readonly DependencyProperty RotationSpeedProperty = DependencyProperty.Register(
        nameof(RotationSpeed), typeof(double), typeof(SkinView),
        new PropertyMetadata(DefaultRotationSpeed, (d, e) => ((SkinView)d).UpdateRenderingSubscription()), IsValidRotationSpeed);

    /// <summary>Получает или задаёт скорость автоматического вращения в градусах в секунду.</summary>
    public double RotationSpeed { get => (double)GetValue(RotationSpeedProperty); set => SetValue(RotationSpeedProperty, value); }

    public static readonly DependencyProperty AutoRotateDelayProperty = DependencyProperty.Register(
        nameof(AutoRotateDelay), typeof(TimeSpan), typeof(SkinView), new PropertyMetadata(TimeSpan.FromSeconds(4)), IsValidAutoRotateDelay);

    /// <summary>Получает или задаёт задержку перед возобновлением вращения после взаимодействия.</summary>
    public TimeSpan AutoRotateDelay { get => (TimeSpan)GetValue(AutoRotateDelayProperty); set => SetValue(AutoRotateDelayProperty, value); }

    public static readonly DependencyProperty MaximumVerticalAngleProperty = DependencyProperty.Register(
        nameof(MaximumVerticalAngle), typeof(double), typeof(SkinView),
        new PropertyMetadata(DefaultMaximumVerticalAngle), IsValidMaximumVerticalAngle);

    /// <summary>Получает или задаёт максимальный угол наклона модели вверх или вниз.</summary>
    public double MaximumVerticalAngle { get => (double)GetValue(MaximumVerticalAngleProperty); set => SetValue(MaximumVerticalAngleProperty, value); }

    public static readonly DependencyProperty MouseSensitivityProperty = DependencyProperty.Register(
        nameof(MouseSensitivity), typeof(double), typeof(SkinView),
        new PropertyMetadata(DefaultMouseSensitivity), IsValidMouseSensitivity);

    /// <summary>Получает или задаёт чувствительность вращения мышью в градусах на DIP.</summary>
    public double MouseSensitivity { get => (double)GetValue(MouseSensitivityProperty); set => SetValue(MouseSensitivityProperty, value); }

    public static readonly DependencyProperty RendererModeProperty = DependencyProperty.Register(
        nameof(RendererMode), typeof(SkinRendererMode), typeof(SkinView),
        new PropertyMetadata(SkinRendererMode.Managed, (d, e) => ((SkinView)d).UpdateRendererMode()), IsValidRendererMode);

    /// <summary>Получает или задаёт рендерер; по умолчанию используется <see cref="SkinRendererMode.Managed"/>.</summary>
    public SkinRendererMode RendererMode { get => (SkinRendererMode)GetValue(RendererModeProperty); set => SetValue(RendererModeProperty, value); }

    public static readonly DependencyProperty SkinSourceProperty = DependencyProperty.Register(
        nameof(SkinSource), typeof(BitmapSource), typeof(SkinView),
        new PropertyMetadata(null, (d, e) => ((SkinView)d).UpdateModel()), IsSupportedSkinSize);

    /// <summary>Получает или задаёт квадратное изображение скина размером 64×64 или кратным ему.</summary>
    public BitmapSource? SkinSource { get => (BitmapSource?)GetValue(SkinSourceProperty); set => SetValue(SkinSourceProperty, value); }

    public SkinView()
    {
        _viewport = new Viewport3D();
        _modelGroup = new Model3DGroup();
        _viewport.Camera = new PerspectiveCamera(new Point3D(0, 0, 50), new Vector3D(0, 0, -1), new Vector3D(0, 1, 0), 45)
        {
            NearPlaneDistance = 25,
            FarPlaneDistance = 100
        };

        var modelVisual = new ModelVisual3D { Content = _modelGroup };
        var transformGroup = new Transform3DGroup();
        _yRotation = new QuaternionRotation3D();
        _xRotation = new QuaternionRotation3D();
        transformGroup.Children.Add(new RotateTransform3D(_yRotation));
        transformGroup.Children.Add(new RotateTransform3D(_xRotation));
        modelVisual.Transform = transformGroup;
        _viewport.Children.Add(modelVisual);

        _display = new Image { Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(_display, BitmapScalingMode.NearestNeighbor);
        _viewport.Visibility = Visibility.Collapsed;
        AddVisualChild(_viewport);
        AddVisualChild(_display);

        Loaded += (s, e) =>
        {
            _lastFrameTime = _clock.Elapsed;
            _lastInteractionTime = _lastFrameTime;
            UpdateRenderingSubscription();
        };
        Unloaded += (s, e) => StopRenderingSubscription();

        Point lastPos = new Point();
        MouseDown += (s, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                lastPos = e.GetPosition(this);
                CaptureMouse();
                _lastInteractionTime = _clock.Elapsed;
                UpdateRenderingSubscription();
            }
        };
        MouseMove += (s, e) =>
        {
            if (!IsMouseCaptured) return;

            var pos = e.GetPosition(this);
            _currentAngleY = NormalizeDegrees(_currentAngleY + (pos.X - lastPos.X) * MouseSensitivity);
            _currentAngleX = Math.Clamp(_currentAngleX + (pos.Y - lastPos.Y) * MouseSensitivity, -MaximumVerticalAngle, MaximumVerticalAngle);

            if (RendererMode == SkinRendererMode.Managed)
            {
                _pendingManagedFrame = true;
                UpdateRenderingSubscription();
            }
            else
            {
                UpdateRotation();
            }

            lastPos = pos;
            _lastInteractionTime = _clock.Elapsed;
        };
        MouseUp += (s, e) =>
        {
            ReleaseMouseCapture();
            if (_pendingManagedFrame)
            {
                _pendingManagedFrame = false;
                RenderCurrentFrame();
            }
            _lastInteractionTime = _clock.Elapsed;
            UpdateRenderingSubscription();
        };
    }

    private void UpdateRendererMode()
    {
        bool useManagedRenderer = RendererMode == SkinRendererMode.Managed;
        _display.Visibility = useManagedRenderer ? Visibility.Visible : Visibility.Collapsed;
        _viewport.Visibility = useManagedRenderer ? Visibility.Collapsed : Visibility.Visible;
        if (!useManagedRenderer)
            UpdateRotation();
        InvalidateArrange();
        UpdateRenderingSubscription();
    }

    private void UpdateRenderingSubscription()
    {
        if (IsLoaded && ((AutoRotate && RotationSpeed > 0) ||
                         (IsMouseCaptured && RendererMode == SkinRendererMode.Managed)))
        {
            if (_renderingSubscribed) return;
            _lastFrameTime = _clock.Elapsed;
            CompositionTarget.Rendering += OnRendering;
            _renderingSubscribed = true;
            return;
        }

        StopRenderingSubscription();
    }

    private void StopRenderingSubscription()
    {
        if (!_renderingSubscribed) return;
        CompositionTarget.Rendering -= OnRendering;
        _renderingSubscribed = false;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var now = _clock.Elapsed;
        var elapsed = now - _lastFrameTime;
        _lastFrameTime = now;

        if (IsMouseCaptured)
        {
            if (_pendingManagedFrame)
            {
                _pendingManagedFrame = false;
                RenderCurrentFrame();
            }
            return;
        }

        if (now - _lastInteractionTime < AutoRotateDelay || elapsed <= TimeSpan.Zero)
            return;

        _currentAngleY = NormalizeDegrees(_currentAngleY + RotationSpeed * elapsed.TotalSeconds);
        if (RendererMode == SkinRendererMode.Managed)
            RenderCurrentFrame();
        else
            UpdateRotation();
    }

    private static double NormalizeDegrees(double angle)
    {
        angle %= 360;
        return angle < 0 ? angle + 360 : angle;
    }

    private static bool IsValidRotationSpeed(object value) =>
        value is double speed && double.IsFinite(speed) && speed >= 0;

    private static bool IsValidAutoRotateDelay(object value) =>
        value is TimeSpan delay && delay >= TimeSpan.Zero;

    private static bool IsValidMaximumVerticalAngle(object value) =>
        value is double angle && double.IsFinite(angle) && angle >= 0 && angle <= 90;

    private static bool IsValidMouseSensitivity(object value) =>
        value is double sensitivity && double.IsFinite(sensitivity) && sensitivity >= 0;

    private static bool IsValidRendererMode(object value) =>
        value is SkinRendererMode mode && Enum.IsDefined(mode);

    private void UpdateRotation()
    {
        _yRotation.Quaternion = new Quaternion(new Vector3D(0, 1, 0), _currentAngleY);
        _xRotation.Quaternion = new Quaternion(new Vector3D(1, 0, 0), _currentAngleX);
    }

    private void UpdateModel()
    {
        if (SkinSource == null)
        {
            _renderer.Clear();
            _modelGroup.Children.Clear();
            RenderCurrentFrame();
            return;
        }

        var baseMesh = new MeshGeometry3D();
        var overlayMesh = new MeshGeometry3D();
        bool isSlim = IsSlimSkin(SkinSource);

        void AddPart(double x, double y, double z, double w, double h, double d, int u, int v, double inf, bool isOverlay, bool isArm = false, bool isLeft = false)
        {
            double actualW = (isArm && isSlim) ? 3 : w;
            double renderX = x + (isArm && isSlim ? (isLeft ? 0.5 : -0.5) : 0);
            AddBoxToMesh(isOverlay ? overlayMesh : baseMesh, renderX, y, z, actualW, h, d, u, v, inf, isOverlay ? 0.08 : 0);
        }

        AddPart(0, 10, 0, 8, 8, 8, 8, 8, 1.0, false);
        AddPart(0, 10, 0, 8, 8, 8, 40, 8, 1.12, true);
        AddPart(0, 0, 0, 8, 12, 4, 20, 20, 1.0, false);
        AddPart(0, 0, 0, 8, 12, 4, 20, 36, 1.06, true);

        if (SkinSource.PixelHeight >= 64)
        {
            AddPart(-6, 0, 0, 4, 12, 4, 44, 20, 1.0, false, true, true);
            AddPart(-6, 0, 0, 4, 12, 4, 44, 36, 1.08, true, true, true);
            AddPart(6, 0, 0, 4, 12, 4, 36, 52, 1.0, false, true, false);
            AddPart(6, 0, 0, 4, 12, 4, 52, 52, 1.08, true, true, false);
            AddPart(-2, -12, 0, 4, 12, 4, 4, 20, 1.0, false);
            AddPart(-2, -12, 0, 4, 12, 4, 4, 36, 1.08, true);
            AddPart(2, -12, 0, 4, 12, 4, 20, 52, 1.0, false);
            AddPart(2, -12, 0, 4, 12, 4, 4, 52, 1.08, true);
        }

        _renderer.SetScene(SkinSource, baseMesh, overlayMesh);
        _modelGroup.Children.Clear();
        _modelGroup.Children.Add(new AmbientLight(Colors.White));

        var image = new Image { Source = SkinSource };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
        var brush = new VisualBrush(image) { ViewportUnits = BrushMappingMode.Absolute };
        RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.NearestNeighbor);
        var material = new DiffuseMaterial(brush);
        _modelGroup.Children.Add(new GeometryModel3D(baseMesh, material) { BackMaterial = material });
        _modelGroup.Children.Add(new GeometryModel3D(overlayMesh, material) { BackMaterial = material });
        UpdateRotation();
        RenderCurrentFrame();
    }

    private static bool IsSlimSkin(BitmapSource skin)
    {
        if (skin.PixelWidth < 64 || skin.PixelWidth != skin.PixelHeight || skin.PixelWidth % 64 != 0) return false;

        const int markerX = 54;
        const int markerY = 20;
        var scaleX = skin.PixelWidth / 64.0;
        var scaleY = skin.PixelHeight / 64.0;
        var x = (int)Math.Floor((markerX + 0.5) * scaleX);
        var y = (int)Math.Floor((markerY + 0.5) * scaleY);
        var pixel = new CroppedBitmap(skin, new Int32Rect(x, y, 1, 1));
        var bgraPixel = new FormatConvertedBitmap(pixel, PixelFormats.Bgra32, null, 0);
        byte[] color = new byte[4];
        bgraPixel.CopyPixels(color, 4, 0);
        return color[3] < 128;
    }

    private static bool IsSupportedSkinSize(object value) =>
        value is null || value is BitmapSource skin && skin.PixelWidth >= 64 &&
        skin.PixelWidth == skin.PixelHeight && skin.PixelWidth % 64 == 0;

    private void AddBoxToMesh(MeshGeometry3D mesh, double x, double y, double z, double w, double h, double d, int u, int v, double inf, double surfaceOffset)
    {
        double hw = w / 2 * inf + surfaceOffset;
        double hh = h / 2 * inf + surfaceOffset;
        double hd = d / 2 * inf + surfaceOffset;
        Point3D[] p = {
            new (x-hw, y+hh, z+hd), new (x+hw, y+hh, z+hd), new (x+hw, y-hh, z+hd), new (x-hw, y-hh, z+hd),
            new (x+hw, y+hh, z-hd), new (x-hw, y+hh, z-hd), new (x-hw, y-hh, z-hd), new (x+hw, y-hh, z-hd)
        };

        double tw = SkinSource!.PixelWidth, th = SkinSource.PixelHeight;
        double scaleX = tw / 64.0, scaleY = th / 64.0;
        const double edgeInset = 0.5;

        void AddFace(Point3D p1, Point3D p2, Point3D p3, Point3D p4, double uS, double vS, double uW, double vH, bool flipUV = false)
        {
            int b = mesh.Positions.Count;
            mesh.Positions.Add(p1); mesh.Positions.Add(p2); mesh.Positions.Add(p3); mesh.Positions.Add(p4);
            double u1 = (uS * scaleX + edgeInset) / tw, v1 = (vS * scaleY + edgeInset) / th;
            double u2 = ((uS + uW) * scaleX - edgeInset) / tw, v2 = ((vS + vH) * scaleY - edgeInset) / th;
            if (flipUV)
            {
                mesh.TextureCoordinates.Add(new Point(u1, v2)); mesh.TextureCoordinates.Add(new Point(u1, v1));
                mesh.TextureCoordinates.Add(new Point(u2, v1)); mesh.TextureCoordinates.Add(new Point(u2, v2));
            }
            else
            {
                mesh.TextureCoordinates.Add(new Point(u1, v1)); mesh.TextureCoordinates.Add(new Point(u2, v1));
                mesh.TextureCoordinates.Add(new Point(u2, v2)); mesh.TextureCoordinates.Add(new Point(u1, v2));
            }
            mesh.TriangleIndices.Add(b); mesh.TriangleIndices.Add(b + 2); mesh.TriangleIndices.Add(b + 1);
            mesh.TriangleIndices.Add(b); mesh.TriangleIndices.Add(b + 3); mesh.TriangleIndices.Add(b + 2);
        }

        AddFace(p[0], p[1], p[2], p[3], u, v, w, h);             // Front
        AddFace(p[1], p[4], p[7], p[2], u + w, v, d, h);         // Right
        AddFace(p[4], p[5], p[6], p[7], u + w + d, v, w, h);     // Back
        AddFace(p[5], p[0], p[3], p[6], u - d, v, d, h);         // Left
        AddFace(p[5], p[4], p[1], p[0], u, v - d, w, d);         // Top
        AddFace(p[2], p[7], p[6], p[3], u + w, v - d, w, d, true); // Bottom
    }

    private void RenderCurrentFrame()
    {
        if (RendererMode != SkinRendererMode.Managed || _frame == null) return;

        _renderer.Render(_pixelBuffer, _frame.PixelWidth, _frame.PixelHeight, _currentAngleX, _currentAngleY);
        _frame.WritePixels(new Int32Rect(0, 0, _frame.PixelWidth, _frame.PixelHeight), _pixelBuffer, _frame.PixelWidth * 4, 0);
    }

    protected override Visual GetVisualChild(int index) => index switch
    {
        0 => _viewport,
        1 => _display,
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    protected override int VisualChildrenCount => 2;

    protected override Size ArrangeOverride(Size sz)
    {
        _viewport.Arrange(new Rect(sz));
        _display.Arrange(new Rect(sz));

        if (RendererMode == SkinRendererMode.Managed)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            int pixelWidth = Math.Max(1, (int)Math.Ceiling(sz.Width * dpi.DpiScaleX));
            int pixelHeight = Math.Max(1, (int)Math.Ceiling(sz.Height * dpi.DpiScaleY));
            if (_frame == null || _frame.PixelWidth != pixelWidth || _frame.PixelHeight != pixelHeight)
            {
                _frame = new WriteableBitmap(pixelWidth, pixelHeight, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Bgra32, null);
                _pixelBuffer = new byte[checked(pixelWidth * pixelHeight * 4)];
                _display.Source = _frame;
            }

            RenderCurrentFrame();
        }

        return sz;
    }
}

internal sealed class ManagedSkinRenderer
{
    private const double CameraDistance = 50;
    private const double FieldOfViewDegrees = 45;
    private const double NearPlaneDistance = 25;
    private const double FarPlaneDistance = 100;
    private const float DepthTieTolerance = 0.0000001f;

    private readonly System.Collections.Generic.List<Triangle> _triangles = new();
    private byte[]? _texture;
    private int _textureWidth;
    private int _textureHeight;
    private float[] _depthBuffer = Array.Empty<float>();
    private byte[] _layerBuffer = Array.Empty<byte>();

    public bool HasScene => _texture is not null && _triangles.Count > 0;

    public void SetScene(BitmapSource skin, MeshGeometry3D baseMesh, MeshGeometry3D overlayMesh)
    {
        var converted = new FormatConvertedBitmap(skin, PixelFormats.Bgra32, null, 0);
        _textureWidth = converted.PixelWidth;
        _textureHeight = converted.PixelHeight;
        _texture = new byte[checked(_textureWidth * _textureHeight * 4)];
        converted.CopyPixels(_texture, _textureWidth * 4, 0);

        _triangles.Clear();
        AddMesh(baseMesh, false);
        AddMesh(overlayMesh, true);
    }

    public void Clear()
    {
        _texture = null;
        _textureWidth = 0;
        _textureHeight = 0;
        _triangles.Clear();
    }

    public void Render(byte[] pixels, int width, int height, double angleX, double angleY)
    {
        int pixelCount = checked(width * height);
        if (pixels.Length < pixelCount * 4)
            throw new ArgumentException("The pixel buffer is smaller than the render target.", nameof(pixels));

        Array.Clear(pixels, 0, pixelCount * 4);
        if (!HasScene || width <= 0 || height <= 0) return;

        EnsureBuffers(pixelCount);
        Array.Fill(_depthBuffer, float.NegativeInfinity, 0, pixelCount);
        Array.Clear(_layerBuffer, 0, pixelCount);

        double radiansX = angleX * Math.PI / 180;
        double radiansY = angleY * Math.PI / 180;
        double cosX = Math.Cos(radiansX);
        double sinX = Math.Sin(radiansX);
        double cosY = Math.Cos(radiansY);
        double sinY = Math.Sin(radiansY);
        double focalLength = height * 0.5 / Math.Tan(FieldOfViewDegrees * Math.PI / 360);

        foreach (var triangle in _triangles)
        {
            if (!TryProject(triangle.A, cosX, sinX, cosY, sinY, focalLength, width, height, out var a) ||
                !TryProject(triangle.B, cosX, sinX, cosY, sinY, focalLength, width, height, out var b) ||
                !TryProject(triangle.C, cosX, sinX, cosY, sinY, focalLength, width, height, out var c))
                continue;

            Rasterize(triangle, a, b, c, pixels, width, height);
        }
    }

    private void AddMesh(MeshGeometry3D mesh, bool isOverlay)
    {
        for (int i = 0; i < mesh.TriangleIndices.Count; i += 3)
        {
            var a = CreateVertex(mesh, mesh.TriangleIndices[i]);
            var b = CreateVertex(mesh, mesh.TriangleIndices[i + 1]);
            var c = CreateVertex(mesh, mesh.TriangleIndices[i + 2]);
            _triangles.Add(new Triangle(a, b, c, isOverlay, HasTransparentTexel(a, b, c)));
        }
    }

    private bool HasTransparentTexel(Vertex a, Vertex b, Vertex c)
    {
        int minX = Math.Clamp((int)Math.Floor(Math.Min(a.U, Math.Min(b.U, c.U)) * _textureWidth), 0, _textureWidth - 1);
        int maxX = Math.Clamp((int)Math.Ceiling(Math.Max(a.U, Math.Max(b.U, c.U)) * _textureWidth) - 1, 0, _textureWidth - 1);
        int minY = Math.Clamp((int)Math.Floor(Math.Min(a.V, Math.Min(b.V, c.V)) * _textureHeight), 0, _textureHeight - 1);
        int maxY = Math.Clamp((int)Math.Ceiling(Math.Max(a.V, Math.Max(b.V, c.V)) * _textureHeight) - 1, 0, _textureHeight - 1);

        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x++)
        {
            if (_texture![(y * _textureWidth + x) * 4 + 3] < 255)
                return true;
        }

        return false;
    }

    private static Vertex CreateVertex(MeshGeometry3D mesh, int index)
    {
        Point3D position = mesh.Positions[index];
        Point uv = mesh.TextureCoordinates[index];
        return new Vertex(position.X, position.Y, position.Z, uv.X, uv.Y);
    }

    private void EnsureBuffers(int pixelCount)
    {
        if (_depthBuffer.Length >= pixelCount) return;
        _depthBuffer = new float[pixelCount];
        _layerBuffer = new byte[pixelCount];
    }

    private static bool TryProject(
        Vertex vertex,
        double cosX,
        double sinX,
        double cosY,
        double sinY,
        double focalLength,
        int width,
        int height,
        out ScreenVertex projected)
    {
        double x = vertex.X * cosY + vertex.Z * sinY;
        double zAfterY = -vertex.X * sinY + vertex.Z * cosY;
        double y = vertex.Y * cosX - zAfterY * sinX;
        double z = vertex.Y * sinX + zAfterY * cosX;
        double cameraDepth = CameraDistance - z;

        if (cameraDepth <= NearPlaneDistance || cameraDepth >= FarPlaneDistance)
        {
            projected = default;
            return false;
        }

        double inverseDepth = 1 / cameraDepth;
        projected = new ScreenVertex(
            width * 0.5 + x * focalLength * inverseDepth,
            height * 0.5 - y * focalLength * inverseDepth,
            inverseDepth,
            vertex.U * inverseDepth,
            vertex.V * inverseDepth);
        return true;
    }

    private void Rasterize(Triangle triangle, ScreenVertex a, ScreenVertex b, ScreenVertex c, byte[] pixels, int width, int height)
    {
        double area = Edge(a.X, a.Y, b.X, b.Y, c.X, c.Y);
        if (Math.Abs(area) < 1e-8) return;
        if (!triangle.HasTransparency && area >= 0) return;

        int minX = Math.Max(0, (int)Math.Floor(Math.Min(a.X, Math.Min(b.X, c.X))));
        int maxX = Math.Min(width - 1, (int)Math.Ceiling(Math.Max(a.X, Math.Max(b.X, c.X))) - 1);
        int minY = Math.Max(0, (int)Math.Floor(Math.Min(a.Y, Math.Min(b.Y, c.Y))));
        int maxY = Math.Min(height - 1, (int)Math.Ceiling(Math.Max(a.Y, Math.Max(b.Y, c.Y))) - 1);
        if (minX > maxX || minY > maxY) return;

        double inverseArea = 1 / area;
        double weightAStepX = (b.Y - c.Y) * inverseArea;
        double weightAStepY = (c.X - b.X) * inverseArea;
        double weightBStepX = (c.Y - a.Y) * inverseArea;
        double weightBStepY = (a.X - c.X) * inverseArea;
        double weightCStepX = (a.Y - b.Y) * inverseArea;
        double weightCStepY = (b.X - a.X) * inverseArea;

        double startX = minX + 0.5;
        double startY = minY + 0.5;
        double weightAStart = Edge(b.X, b.Y, c.X, c.Y, startX, startY) * inverseArea;
        double weightBStart = Edge(c.X, c.Y, a.X, a.Y, startX, startY) * inverseArea;
        double weightCStart = 1 - weightAStart - weightBStart;

        double inverseDepthA = a.InverseDepth;
        double inverseDepthB = b.InverseDepth;
        double inverseDepthC = c.InverseDepth;
        double uOverDepthA = a.UOverDepth;
        double uOverDepthB = b.UOverDepth;
        double uOverDepthC = c.UOverDepth;
        double vOverDepthA = a.VOverDepth;
        double vOverDepthB = b.VOverDepth;
        double vOverDepthC = c.VOverDepth;

        double inverseDepthStepX = weightAStepX * inverseDepthA + weightBStepX * inverseDepthB + weightCStepX * inverseDepthC;
        double inverseDepthStepY = weightAStepY * inverseDepthA + weightBStepY * inverseDepthB + weightCStepY * inverseDepthC;
        double uOverDepthStepX = weightAStepX * uOverDepthA + weightBStepX * uOverDepthB + weightCStepX * uOverDepthC;
        double uOverDepthStepY = weightAStepY * uOverDepthA + weightBStepY * uOverDepthB + weightCStepY * uOverDepthC;
        double vOverDepthStepX = weightAStepX * vOverDepthA + weightBStepX * vOverDepthB + weightCStepX * vOverDepthC;
        double vOverDepthStepY = weightAStepY * vOverDepthA + weightBStepY * vOverDepthB + weightCStepY * vOverDepthC;

        double inverseDepthRow = weightAStart * inverseDepthA + weightBStart * inverseDepthB + weightCStart * inverseDepthC;
        double uOverDepthRow = weightAStart * uOverDepthA + weightBStart * uOverDepthB + weightCStart * uOverDepthC;
        double vOverDepthRow = weightAStart * vOverDepthA + weightBStart * vOverDepthB + weightCStart * vOverDepthC;
        double edgeAStepX = b.Y - c.Y;
        double edgeBStepX = c.Y - a.Y;
        double edgeCStepX = a.Y - b.Y;
        double edgeAStepY = c.X - b.X;
        double edgeBStepY = a.X - c.X;
        double edgeCStepY = b.X - a.X;
        double edgeARow = Edge(b.X, b.Y, c.X, c.Y, startX, startY);
        double edgeBRow = Edge(c.X, c.Y, a.X, a.Y, startX, startY);
        double edgeCRow = Edge(a.X, a.Y, b.X, b.Y, startX, startY);
        double edgeSign = area > 0 ? 1 : -1;

        for (int y = minY; y <= maxY; y++)
        {
            double edgeA = edgeARow;
            double edgeB = edgeBRow;
            double edgeC = edgeCRow;
            double inverseDepth = inverseDepthRow;
            double uOverDepth = uOverDepthRow;
            double vOverDepth = vOverDepthRow;
            for (int x = minX; x <= maxX; x++)
            {
                if (edgeA * edgeSign >= -1e-9 && edgeB * edgeSign >= -1e-9 && edgeC * edgeSign >= -1e-9 && inverseDepth > 0)
                {
                    float testDepth = (float)inverseDepth;
                    int index = y * width + x;
                    float storedDepth = _depthBuffer[index];
                    byte layer = triangle.IsOverlay ? (byte)1 : (byte)0;
                    if (testDepth > storedDepth + DepthTieTolerance ||
                        (Math.Abs(testDepth - storedDepth) <= DepthTieTolerance && layer >= _layerBuffer[index]))
                    {
                        double reciprocalDepth = 1 / inverseDepth;
                        int textureX = Math.Clamp((int)(uOverDepth * reciprocalDepth * _textureWidth), 0, _textureWidth - 1);
                        int textureY = Math.Clamp((int)(vOverDepth * reciprocalDepth * _textureHeight), 0, _textureHeight - 1);
                        int textureIndex = (textureY * _textureWidth + textureX) * 4;
                        byte alpha = _texture![textureIndex + 3];
                        if (alpha != 0)
                        {
                            BlendPixel(pixels, index * 4, _texture, textureIndex, alpha);
                            _depthBuffer[index] = testDepth;
                            _layerBuffer[index] = layer;
                        }
                    }
                }

                edgeA += edgeAStepX;
                edgeB += edgeBStepX;
                edgeC += edgeCStepX;
                inverseDepth += inverseDepthStepX;
                uOverDepth += uOverDepthStepX;
                vOverDepth += vOverDepthStepX;
            }

            edgeARow += edgeAStepY;
            edgeBRow += edgeBStepY;
            edgeCRow += edgeCStepY;
            inverseDepthRow += inverseDepthStepY;
            uOverDepthRow += uOverDepthStepY;
            vOverDepthRow += vOverDepthStepY;
        }
    }

    private static void BlendPixel(byte[] target, int targetIndex, byte[] source, int sourceIndex, byte alpha)
    {
        if (alpha == 255)
        {
            target[targetIndex] = source[sourceIndex];
            target[targetIndex + 1] = source[sourceIndex + 1];
            target[targetIndex + 2] = source[sourceIndex + 2];
            target[targetIndex + 3] = 255;
            return;
        }

        double sourceAlpha = alpha / 255.0;
        double destinationAlpha = target[targetIndex + 3] / 255.0;
        double resultAlpha = sourceAlpha + destinationAlpha * (1 - sourceAlpha);
        if (resultAlpha <= 0) return;

        double destinationWeight = destinationAlpha * (1 - sourceAlpha);
        target[targetIndex] = ToByte((source[sourceIndex] * sourceAlpha + target[targetIndex] * destinationWeight) / resultAlpha);
        target[targetIndex + 1] = ToByte((source[sourceIndex + 1] * sourceAlpha + target[targetIndex + 1] * destinationWeight) / resultAlpha);
        target[targetIndex + 2] = ToByte((source[sourceIndex + 2] * sourceAlpha + target[targetIndex + 2] * destinationWeight) / resultAlpha);
        target[targetIndex + 3] = ToByte(resultAlpha * 255);
    }

    private static byte ToByte(double value) => (byte)Math.Clamp((int)Math.Round(value), 0, 255);

    private static double Edge(double ax, double ay, double bx, double by, double px, double py) =>
        (bx - ax) * (py - ay) - (by - ay) * (px - ax);

    private readonly record struct Vertex(double X, double Y, double Z, double U, double V);
    private readonly record struct ScreenVertex(double X, double Y, double InverseDepth, double UOverDepth, double VOverDepth);
    private readonly record struct Triangle(Vertex A, Vertex B, Vertex C, bool IsOverlay, bool HasTransparency);
}
