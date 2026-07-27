using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using LeyLine.Resources;
using OCCSharp;

namespace Lcsc2Ad.App;

/// <summary>
/// Reads STEP geometry and XCAF surface colors, then performs preview tessellation in parallel.
/// The original STEP remains untouched; these tolerances only affect the on-screen mesh.
/// </summary>
internal static class ParallelStepMeshReader
{
    // Preview tessellation must preserve continuous solids. Coarser OCCT
    // tessellation is preferable to dropping individual faces after meshing,
    // which can tear BGA substrates and curved package bodies.
    private const double RelativeLinearDeflection = 0.60;
    private const double AngularDeflectionDegrees = 15;

    static ParallelStepMeshReader()
    {
        Interface_Static.SetCVal("read.step.product.name", "1");
        Interface_Static.SetCVal("read.step.shape.repr", "1");
    }

    public static IReadOnlyList<StepSourceMesh> Read(string path)
    {
        using var reader = new STEPCAFControl_Reader();
        reader.SetColorMode(true);
        reader.SetNameMode(true);
        var status = reader.ReadFile(path);
        if (status != IFSelect_ReturnStatus.IFSelect_RetDone)
        {
            throw new IOException($"读取 STEP 文件失败，OCCT 状态为 {status}。");
        }

        using var documentName = new TCollection_ExtendedString("MDTV-XCAF");
        var document = new TDocStd_Document(documentName);
        try
        {
            using var progress = new Message_ProgressRange();
            if (!reader.Transfer(document, progress))
            {
                throw new IOException("STEP 文件无法转换为带颜色的 XCAF 文档。");
            }

            using var mainLabel = document.Main();
            using var shapeTool = XCAFDoc_DocumentTool.ShapeTool(mainLabel);
            using var colorTool = XCAFDoc_DocumentTool.ColorTool(mainLabel);
            using var root = shapeTool.GetOneShape();
            if (root.IsNull())
            {
                throw new IOException("STEP 文件没有可转换的根几何体。");
            }

            Triangulate(root);
            var groups = new Dictionary<MeshGroupKey, MeshGeometry3D>();
            var fallbackGroup = 0;
            var solidCount = 0;
            foreach (var solid in root.TraverseTransientSolids())
            {
                using (solid)
                {
                    solidCount++;
                    var solidColor = ReadColor(colorTool, solid);
                    foreach (var face in solid.TraverseTransientFaces())
                    {
                        using (face)
                        {
                            var faceColor = ReadColor(colorTool, face) ?? solidColor;
                            var key = MeshGroupKey.Create(faceColor, fallbackGroup);
                            AppendFace(GetOrCreate(groups, key), face);
                        }
                    }

                    fallbackGroup++;
                }
            }

            if (solidCount == 0)
            {
                var rootColor = ReadColor(colorTool, root);
                foreach (var face in root.TraverseTransientFaces())
                {
                    using (face)
                    {
                        var faceColor = ReadColor(colorTool, face) ?? rootColor;
                        var key = MeshGroupKey.Create(faceColor, fallbackGroup);
                        AppendFace(GetOrCreate(groups, key), face);
                    }
                }
            }

            var meshes = groups
                .Where(pair => pair.Value.Positions.Count > 0 && pair.Value.TriangleIndices.Count > 0)
                .Select(pair => new StepSourceMesh(pair.Value, pair.Key.ToColor()))
                .ToArray();
            if (meshes.Length == 0)
            {
                throw new InvalidDataException("STEP 文件没有生成可显示的三角网格。");
            }

            return meshes;
        }
        finally
        {
            DisposeDocument(document);
        }
    }

    private static void DisposeDocument(TDocStd_Document document)
    {
        // OCCSharp 7.8 exposes two protected C++ destructor layers as MethodAccessException.
        // Re-entering Dispose clears one ownership layer at a time; the final call releases
        // the Standard_Transient handle and suppresses its finalizer.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                document.Dispose();
                return;
            }
            catch (MethodAccessException) when (attempt < 3)
            {
                // Continue until the public Standard_Transient destructor owns the handle.
            }
        }
    }

    private static void Triangulate(TopoDS_Shape shape)
    {
        BRepTools.Update(shape);
        var angularRadians = AngularDeflectionDegrees / 180d * Math.PI;
        using var mesher = new BRepMesh_IncrementalMesh(
            shape,
            RelativeLinearDeflection,
            isRelative: true,
            angularRadians,
            isInParallel: true);
        if (!mesher.IsDone())
        {
            throw new InvalidDataException($"OCCT 并行三角化失败，状态标志 {mesher.GetStatusFlags()}。");
        }

        BRepTools.Update(shape);
    }

    private static Color? ReadColor(XCAFDoc_ColorTool colorTool, TopoDS_Shape shape)
    {
        using var color = new Quantity_Color();
        foreach (var colorType in new[]
                 {
                     XCAFDoc_ColorType.XCAFDoc_ColorSurf,
                     XCAFDoc_ColorType.XCAFDoc_ColorGen,
                     XCAFDoc_ColorType.XCAFDoc_ColorCurv
                 })
        {
            if (colorTool.GetInstanceColor(shape, colorType, color) ||
                colorTool.GetColor(shape, colorType, color))
            {
                return Color.FromRgb(ToByte(color.Red()), ToByte(color.Green()), ToByte(color.Blue()));
            }
        }

        return null;
    }

    private static byte ToByte(double value) => (byte)Math.Round(Math.Clamp(value, 0, 1) * 255);

    private static MeshGeometry3D GetOrCreate(
        IDictionary<MeshGroupKey, MeshGeometry3D> groups,
        MeshGroupKey key)
    {
        if (!groups.TryGetValue(key, out var mesh))
        {
            mesh = new MeshGeometry3D();
            groups.Add(key, mesh);
        }

        return mesh;
    }

    private static void AppendFace(MeshGeometry3D target, TopoDS_Face face)
    {
        using var location = new TopLoc_Location();
        using var triangulation = BRep_Tool.Triangulation(face, location, 0u);
        if (triangulation is null || triangulation.NbNodes() == 0 || triangulation.NbTriangles() == 0)
        {
            return;
        }

        if (!triangulation.HasNormals())
        {
            triangulation.ComputeNormals();
        }

        using var transformation = location.Transformation();
        var reversed = face.Orientation() == TopAbs_Orientation.TopAbs_REVERSED;
        var baseIndex = target.Positions.Count;
        var hasUvNodes = triangulation.HasUVNodes();
        for (var nodeIndex = 1; nodeIndex <= triangulation.NbNodes(); nodeIndex++)
        {
            using var point = triangulation.Node(nodeIndex);
            point.Transform(transformation);
            target.Positions.Add(new Point3D(point.X(), point.Y(), point.Z()));

            using var normal = triangulation.Normal(nodeIndex);
            normal.Transform(transformation);
            var direction = reversed ? -1d : 1d;
            target.Normals.Add(new Vector3D(
                normal.X() * direction,
                normal.Y() * direction,
                normal.Z() * direction));

            if (hasUvNodes)
            {
                using var uv = triangulation.UVNode(nodeIndex);
                target.TextureCoordinates.Add(new Point(uv.X(), uv.Y()));
            }
            else
            {
                target.TextureCoordinates.Add(default);
            }
        }

        for (var triangleIndex = 1; triangleIndex <= triangulation.NbTriangles(); triangleIndex++)
        {
            using var triangle = triangulation.Triangle(triangleIndex);
            var first = 0;
            var second = 0;
            var third = 0;
            triangle.Get(ref first, ref second, ref third);
            if (reversed)
            {
                (second, third) = (third, second);
            }

            target.TriangleIndices.Add(baseIndex + first - 1);
            target.TriangleIndices.Add(baseIndex + second - 1);
            target.TriangleIndices.Add(baseIndex + third - 1);
        }
    }

    private readonly record struct MeshGroupKey(bool HasColor, uint Argb, int FallbackGroup)
    {
        public static MeshGroupKey Create(Color? color, int fallbackGroup)
        {
            return color is { } value
                ? new MeshGroupKey(true, ((uint)value.A << 24) | ((uint)value.R << 16) | ((uint)value.G << 8) | value.B, 0)
                : new MeshGroupKey(false, 0, fallbackGroup);
        }

        public Color? ToColor()
        {
            return HasColor
                ? Color.FromArgb((byte)(Argb >> 24), (byte)(Argb >> 16), (byte)(Argb >> 8), (byte)Argb)
                : null;
        }
    }
}
