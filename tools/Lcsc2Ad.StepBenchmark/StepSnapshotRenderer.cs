using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using Lcsc2Ad.App;

internal static class StepSnapshotRenderer
{
    public static Task<string> RenderBottomAsync(StepMaterialModel model, string outputPath)
    {
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                RenderBottom(model, outputPath);
                completion.SetResult(outputPath);
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static void RenderBottom(StepMaterialModel model, string outputPath)
    {
        const int width = 1100;
        const int height = 760;
        var viewport = new Viewport3D
        {
            Width = width,
            Height = height,
            ClipToBounds = true
        };
        var scene = new Model3DGroup();
        scene.Children.Add(new AmbientLight(Color.FromRgb(96, 96, 96)));
        scene.Children.Add(new DirectionalLight(Colors.White, new Vector3D(-1, -1, -2.2)));
        scene.Children.Add(new DirectionalLight(Color.FromRgb(195, 205, 218), new Vector3D(1, 0.5, 0.7)));
        foreach (var part in model.Parts)
        {
            var material = CreateMaterial(part);
            scene.Children.Add(new GeometryModel3D(part.Mesh, material) { BackMaterial = material });
        }

        viewport.Children.Add(new ModelVisual3D { Content = scene });
        var target = new Point3D(
            model.Bounds.X + model.Bounds.SizeX / 2,
            model.Bounds.Y + model.Bounds.SizeY / 2,
            model.Bounds.Z + model.Bounds.SizeZ / 2);
        var radius = Math.Max(1, Math.Max(model.Bounds.SizeX, Math.Max(model.Bounds.SizeY, model.Bounds.SizeZ)));
        var yaw = 38d / 180d * Math.PI;
        var pitch = -32d / 180d * Math.PI;
        var distance = radius * 3.15;
        var horizontalDistance = distance * Math.Cos(pitch);
        var offset = new Vector3D(
            horizontalDistance * Math.Cos(yaw),
            horizontalDistance * Math.Sin(yaw),
            distance * Math.Sin(pitch));
        viewport.Camera = new PerspectiveCamera
        {
            Position = target + offset,
            LookDirection = -offset,
            UpDirection = new Vector3D(0, 0, 1),
            FieldOfView = 38,
            NearPlaneDistance = Math.Max(0.01, radius / 1000),
            FarPlaneDistance = radius * 100
        };

        var root = new Border
        {
            Width = width,
            Height = height,
            Background = new SolidColorBrush(Color.FromRgb(235, 235, 235)),
            Child = viewport
        };
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
        encoder.Save(stream);
    }

    private static Material CreateMaterial(StepMaterialMesh part)
    {
        var material = new MaterialGroup();
        material.Children.Add(new DiffuseMaterial(new SolidColorBrush(part.SourceColor)));
        if (part.Role == StepMaterialRole.Metal)
        {
            material.Children.Add(new EmissiveMaterial(new SolidColorBrush(Color.FromRgb(82, 86, 94))));
        }

        material.Children.Add(new SpecularMaterial(
            part.Role == StepMaterialRole.Metal ? Brushes.White : new SolidColorBrush(Color.FromRgb(120, 120, 120)),
            part.Role == StepMaterialRole.Metal ? 72 : 24));
        return material;
    }
}
