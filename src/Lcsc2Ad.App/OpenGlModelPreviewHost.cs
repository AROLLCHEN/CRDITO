using System.Windows.Forms.Integration;
using System.Windows.Media.Media3D;
using Lcsc2Ad.Core.Models;
using OpenTK.Graphics;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;
using OpenTK.WinForms;
using OpenTK.Windowing.Common;

namespace Lcsc2Ad.App;

/// <summary>
/// GPU-backed STEP preview. It follows the retained VBO/EBO rendering approach
/// used by lceda_step_downloader, while keeping this application's OCCT mesh
/// reader, material classification and JLC placement transform.
/// </summary>
public sealed class OpenGlModelPreviewHost : WindowsFormsHost
{
    private readonly GLControl _control;
    private OpenGlPreviewScene? _pendingScene;
    private int _vertexArray;
    private int _vertexBuffer;
    private int _indexBuffer;
    private int _program;
    private int _indexCount;
    private float _yaw = 38;
    private float _pitch = 27;
    private float _zoom = 1;
    private Vector3 _right, _screenUp;
    private float _worldPerPixel;
    private Vector3 _target = Vector3.Zero;
    private bool _rotating;
    private bool _panning;
    private System.Drawing.Point _dragStart;
    private Vector3 _dragTarget;
    private bool _disposed;

    public OpenGlModelPreviewHost()
    {
        var settings = new GLControlSettings
        {
            API = ContextAPI.OpenGL,
            APIVersion = new Version(3, 3),
            Profile = ContextProfile.Core,
            Flags = ContextFlags.ForwardCompatible,
            NumberOfSamples = 4
        };
        _control = new GLControl(settings)
        {
            BackColor = System.Drawing.Color.FromArgb(232, 232, 232),
            Dock = System.Windows.Forms.DockStyle.Fill,
            TabStop = true
        };
        _control.Load += OnLoad;
        _control.Paint += OnPaint;
        _control.Resize += (_, _) => _control.Invalidate();
        _control.MouseDown += OnMouseDown;
        _control.MouseUp += OnMouseUp;
        _control.MouseMove += OnMouseMove;
        _control.MouseWheel += OnMouseWheel;
        Child = _control;
    }

    internal void SetScene(OpenGlPreviewScene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        _pendingScene = scene;
        _yaw = 38;
        _pitch = 27;
        _zoom = 1;
        _target = Vector3.Zero;
        if (_control.IsHandleCreated)
        {
            UploadPendingScene();
        }
    }

    public void ClearScene()
    {
        _pendingScene = null;
        _indexCount = 0;
        if (_control.IsHandleCreated)
        {
            _control.MakeCurrent();
            DeleteBuffers();
            _control.Invalidate();
        }
    }

    public void SetView(string view)
    {
        _target = Vector3.Zero;
        _zoom = 1;
        (_yaw, _pitch) = view switch
        {
            "Top" => (0, 90),
            "Bottom" => (0, -90),
            "Front" => (0, 0),
            "Right" => (90, 0),
            "Back" => (180, 0),
            "Left" => (-90, 0),
            _ => (38, 27)
        };
        _control.Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            if (_control.IsHandleCreated)
            {
                _control.MakeCurrent();
                DeleteBuffers();
                if (_program != 0)
                {
                    GL.DeleteProgram(_program);
                    _program = 0;
                }
            }

            _control.Dispose();
        }

        base.Dispose(disposing);
    }

    private void OnLoad(object? sender, EventArgs e)
    {
        _control.MakeCurrent();
        _program = CreateProgram();
        GL.Enable(EnableCap.DepthTest);
        GL.Enable(EnableCap.Multisample);
        UploadPendingScene();
    }

    private void UploadPendingScene()
    {
        if (_pendingScene is null || _program == 0)
        {
            return;
        }

        _control.MakeCurrent();
        DeleteBuffers();
        _vertexArray = GL.GenVertexArray();
        _vertexBuffer = GL.GenBuffer();
        _indexBuffer = GL.GenBuffer();
        GL.BindVertexArray(_vertexArray);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _vertexBuffer);
        GL.BufferData(BufferTarget.ArrayBuffer, _pendingScene.Vertices.Length * sizeof(float), _pendingScene.Vertices, BufferUsageHint.StaticDraw);
        GL.BindBuffer(BufferTarget.ElementArrayBuffer, _indexBuffer);
        GL.BufferData(BufferTarget.ElementArrayBuffer, _pendingScene.Indices.Length * sizeof(uint), _pendingScene.Indices, BufferUsageHint.StaticDraw);

        const int stride = 9 * sizeof(float);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, stride, 0);
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, stride, 3 * sizeof(float));
        GL.EnableVertexAttribArray(1);
        GL.VertexAttribPointer(2, 3, VertexAttribPointerType.Float, false, stride, 6 * sizeof(float));
        GL.EnableVertexAttribArray(2);
        GL.BindVertexArray(0);
        _indexCount = _pendingScene.Indices.Length;
        _control.Invalidate();
    }

    private void OnPaint(object? sender, System.Windows.Forms.PaintEventArgs e)
    {
        if (!_control.IsHandleCreated || _control.ClientSize.Width <= 0 || _control.ClientSize.Height <= 0)
        {
            return;
        }

        _control.MakeCurrent();
        GL.Viewport(0, 0, _control.ClientSize.Width, _control.ClientSize.Height);
        // The GL child window must always clear and swap, even when no STEP scene
        // has been uploaded yet. Returning before the clear leaves newly exposed
        // pixels undefined after a resize and produces copies of neighbouring WPF
        // controls inside the preview surface.
        var hasScene = _program != 0 && _indexCount > 0;
        if (hasScene)
        {
            GL.ClearColor(0.91f, 0.91f, 0.91f, 1f);
        }
        else
        {
            const float emptyBackground = 0x17 / 255f;
            GL.ClearColor(emptyBackground, emptyBackground, emptyBackground, 1f);
        }

        GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);

        if (!hasScene)
        {
            _control.SwapBuffers();
            return;
        }

        GL.UseProgram(_program);

        var yawRadians = MathHelper.DegreesToRadians(_yaw);
        var pitchRadians = MathHelper.DegreesToRadians(_pitch);
        var direction = new Vector3(MathF.Cos(pitchRadians) * MathF.Sin(yawRadians),
            -MathF.Cos(pitchRadians) * MathF.Cos(yawRadians), MathF.Sin(pitchRadians));
        var up = MathF.Abs(_pitch) == 90 ? Vector3.UnitY : Vector3.UnitZ;
        _right = Vector3.Normalize(Vector3.Cross(up, direction));
        _screenUp = Vector3.Cross(direction, _right);
        var cameraPosition = _target + direction * 5;
        var view = Matrix4.LookAt(cameraPosition, _target, _screenUp);
        // Project the normalized box on both camera axes. CAD orthographic
        // views keep parallel pads parallel, even in tall compact panes.
        var size = _control.ClientSize;
        var aspect = size.Width / (float)size.Height;
        var half = _pendingScene!.HalfExtents;
        float Span(Vector3 axis) => MathF.Abs(axis.X) * half.X + MathF.Abs(axis.Y) * half.Y + MathF.Abs(axis.Z) * half.Z;
        var height = 2 * MathF.Max(0.001f, MathF.Max(Span(_right) / aspect, Span(_screenUp))) / (0.84f * _zoom);
        _worldPerPixel = height / size.Height;
        var projection = Matrix4.CreateOrthographic(height * aspect, height, 0.01f, 100f);

        // The OpenTK 4.0 GLControl backend accepts Matrix4 in OpenGL's native
        // layout. Its UniformMatrix4 overload must not transpose these values.
        GL.UniformMatrix4(GL.GetUniformLocation(_program, "uView"), false, ref view);
        GL.UniformMatrix4(GL.GetUniformLocation(_program, "uProjection"), false, ref projection);
        GL.Uniform3(GL.GetUniformLocation(_program, "uLightDirection"), Vector3.Normalize(cameraPosition - _target));
        GL.BindVertexArray(_vertexArray);
        GL.DrawElements(PrimitiveType.Triangles, _indexCount, DrawElementsType.UnsignedInt, 0);
        GL.BindVertexArray(0);
        GL.UseProgram(0);
        _control.SwapBuffers();
    }

    private void OnMouseDown(object? sender, System.Windows.Forms.MouseEventArgs e)
    {
        _control.Focus();
        _dragStart = e.Location;
        _dragTarget = _target;
        _rotating = e.Button == System.Windows.Forms.MouseButtons.Left;
        _panning = e.Button == System.Windows.Forms.MouseButtons.Middle;
    }

    private void OnMouseUp(object? sender, System.Windows.Forms.MouseEventArgs e)
    {
        _rotating = false;
        _panning = false;
    }

    private void OnMouseMove(object? sender, System.Windows.Forms.MouseEventArgs e)
    {
        var deltaX = e.X - _dragStart.X;
        var deltaY = e.Y - _dragStart.Y;
        if (_rotating)
        {
            _yaw -= deltaX * 0.42f;
            _pitch = Math.Clamp(_pitch + deltaY * 0.36f, -89.5f, 89.5f);
            _dragStart = e.Location;
            _control.Invalidate();
        }
        else if (_panning)
        {
            _target = _dragTarget + (_screenUp * deltaY - _right * deltaX) * _worldPerPixel;
            _control.Invalidate();
        }
    }

    private void OnMouseWheel(object? sender, System.Windows.Forms.MouseEventArgs e)
    {
        _zoom = Math.Clamp(_zoom * MathF.Pow(1.18f, e.Delta / 120f), 0.2f, 12f);
        _control.Invalidate();
    }

    private int CreateProgram()
    {
        const string vertexShader = """
            #version 330 core
            layout (location = 0) in vec3 aPosition;
            layout (location = 1) in vec3 aNormal;
            layout (location = 2) in vec3 aColor;
            uniform mat4 uView;
            uniform mat4 uProjection;
            out vec3 vNormal;
            out vec3 vColor;
            void main() {
                vNormal = aNormal;
                vColor = aColor;
                gl_Position = uProjection * uView * vec4(aPosition, 1.0);
            }
            """;
        const string fragmentShader = """
            #version 330 core
            in vec3 vNormal;
            in vec3 vColor;
            uniform vec3 uLightDirection;
            out vec4 outputColor;
            void main() {
                float diffuse = max(dot(normalize(vNormal), normalize(uLightDirection)), 0.0);
                vec3 shaded = vColor * (0.35 + 0.65 * diffuse);
                outputColor = vec4(shaded, 1.0);
            }
            """;
        var vertex = CompileShader(ShaderType.VertexShader, vertexShader);
        var fragment = CompileShader(ShaderType.FragmentShader, fragmentShader);
        var program = GL.CreateProgram();
        GL.AttachShader(program, vertex);
        GL.AttachShader(program, fragment);
        GL.LinkProgram(program);
        GL.GetProgram(program, GetProgramParameterName.LinkStatus, out var linked);
        GL.DeleteShader(vertex);
        GL.DeleteShader(fragment);
        if (linked == 0)
        {
            var details = GL.GetProgramInfoLog(program);
            GL.DeleteProgram(program);
            throw new InvalidOperationException($"OpenGL 着色器链接失败：{details}");
        }

        return program;
    }

    private static int CompileShader(ShaderType type, string source)
    {
        var shader = GL.CreateShader(type);
        GL.ShaderSource(shader, source);
        GL.CompileShader(shader);
        GL.GetShader(shader, ShaderParameter.CompileStatus, out var compiled);
        if (compiled != 0)
        {
            return shader;
        }

        var details = GL.GetShaderInfoLog(shader);
        GL.DeleteShader(shader);
        throw new InvalidOperationException($"OpenGL {type} 编译失败：{details}");
    }

    private void DeleteBuffers()
    {
        if (_indexBuffer != 0)
        {
            GL.DeleteBuffer(_indexBuffer);
            _indexBuffer = 0;
        }

        if (_vertexBuffer != 0)
        {
            GL.DeleteBuffer(_vertexBuffer);
            _vertexBuffer = 0;
        }

        if (_vertexArray != 0)
        {
            GL.DeleteVertexArray(_vertexArray);
            _vertexArray = 0;
        }
    }
}

internal sealed record OpenGlPreviewScene(float[] Vertices, uint[] Indices, int VertexCount, int TriangleCount, Vector3 HalfExtents)
{
    public static OpenGlPreviewScene Create(StepMaterialModel model, ThreeDModelPlacement? placement)
    {
        var transform = CreatePlacementTransform(placement);
        var bounds = Rect3D.Empty;
        var rawVertices = new List<float>(model.VertexCount * 9);
        var indices = new List<uint>(model.TriangleCount * 3);
        foreach (var part in model.Parts)
        {
            var mesh = part.Mesh;
            var baseIndex = rawVertices.Count / 9;
            foreach (var point in mesh.Positions)
            {
                var positioned = transform.Transform(point);
                bounds.Union(positioned);
                rawVertices.Add((float)positioned.X);
                rawVertices.Add((float)positioned.Y);
                rawVertices.Add((float)positioned.Z);
                rawVertices.Add(0);
                rawVertices.Add(0);
                rawVertices.Add(1);
                rawVertices.Add(part.SourceColor.R / 255f);
                rawVertices.Add(part.SourceColor.G / 255f);
                rawVertices.Add(part.SourceColor.B / 255f);
            }

            for (var index = 0; index < mesh.Positions.Count; index++)
            {
                var normal = mesh.Normals.Count > index ? transform.Transform(mesh.Normals[index]) : new Vector3D(0, 0, 1);
                normal.Normalize();
                var offset = (baseIndex + index) * 9 + 3;
                rawVertices[offset] = (float)normal.X;
                rawVertices[offset + 1] = (float)normal.Y;
                rawVertices[offset + 2] = (float)normal.Z;
            }

            foreach (var index in mesh.TriangleIndices)
            {
                indices.Add((uint)(baseIndex + index));
            }
        }

        var center = new Point3D(
            bounds.X + bounds.SizeX / 2,
            bounds.Y + bounds.SizeY / 2,
            bounds.Z + bounds.SizeZ / 2);
        var scale = 2d / Math.Max(0.001, Math.Max(bounds.SizeX, Math.Max(bounds.SizeY, bounds.SizeZ)));
        for (var offset = 0; offset < rawVertices.Count; offset += 9)
        {
            rawVertices[offset] = (float)((rawVertices[offset] - center.X) * scale);
            rawVertices[offset + 1] = (float)((rawVertices[offset + 1] - center.Y) * scale);
            rawVertices[offset + 2] = (float)((rawVertices[offset + 2] - center.Z) * scale);
        }

        var half = new Vector3((float)bounds.SizeX, (float)bounds.SizeY, (float)bounds.SizeZ) * (float)(scale * 0.5);
        return new OpenGlPreviewScene(rawVertices.ToArray(), indices.ToArray(), rawVertices.Count / 9, indices.Count / 3, half);
    }

    private static Transform3D CreatePlacementTransform(ThreeDModelPlacement? sourcePlacement)
    {
        var placement = AltiumModelPlacementProjection.FromJlc(sourcePlacement);
        var transform = new Transform3DGroup();
        AddRotation(transform, new Vector3D(0, 0, 1), placement.RotationZDegrees);
        AddRotation(transform, new Vector3D(1, 0, 0), placement.RotationXDegrees);
        AddRotation(transform, new Vector3D(0, 1, 0), placement.RotationYDegrees);
        transform.Children.Add(new TranslateTransform3D(
            placement.OffsetXUm / 1000d,
            placement.OffsetYUm / 1000d,
            placement.OffsetZUm / 1000d));
        transform.Freeze();
        return transform;
    }

    private static void AddRotation(Transform3DGroup target, Vector3D axis, double angle)
    {
        if (Math.Abs(angle) > 0.000_001)
        {
            target.Children.Add(new RotateTransform3D(new AxisAngleRotation3D(axis, angle)));
        }
    }
}
