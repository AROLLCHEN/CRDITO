using System.Reflection;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Providers.Models;
using OpenMcdf;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Altium.Serialization.Readers;
using CorePadShape = Lcsc2Ad.Core.Models.PadShape;

if (args is ["--fixture"])
{
    var output = Path.Combine(Path.GetTempPath(), $"lcsc2ad-cfb-{Guid.NewGuid():N}");
    try
    {
        var files = AltiumLibraryExporter.Export(CreateFixture(), output);
        Inspect(files.SchematicLibraryPath);
        Inspect(files.PcbLibraryPath);
        return 0;
    }
    finally
    {
        if (Directory.Exists(output))
        {
            Directory.Delete(output, recursive: true);
        }
    }
}

if (args is ["--read", var libraryPath] && File.Exists(libraryPath))
{
    if (libraryPath.EndsWith(".SchLib", StringComparison.OrdinalIgnoreCase))
    {
        using var input = File.OpenRead(libraryPath);
        var library = new SchLibReader().Read(input);
        Console.WriteLine($"SchLib: components={library.Components.Count}, diagnostics={library.Diagnostics.Count}");
        foreach (var component in library.Components.Cast<SchComponent>())
        {
            Console.WriteLine($"{component.Name}: pins={component.Pins.Count}, lines={component.Lines.Count}, rectangles={component.Rectangles.Count}, units={component.PartCount}, implementations={component.Implementations.Count}");
            foreach (var implementation in component.Implementations.Cast<SchImplementation>())
            {
                Console.WriteLine(
                    $"  implementation: name={implementation.ModelName}, type={implementation.ModelType}, " +
                    $"current={implementation.IsCurrent}, inaccessible={implementation.IsNotAccessible}, " +
                    $"kinds={string.Join(",", implementation.DataFileKinds)}, " +
                    $"files={string.Join(",", implementation.DataFileEntities)}");
            }
            foreach (var pin in component.Pins.Cast<SchPin>().OrderBy(pin => pin.OwnerPartId).ThenBy(pin => pin.Designator, StringComparer.Ordinal))
            {
                Console.WriteLine(
                    $"  pin {pin.Designator}: name={pin.Name}, unit={pin.OwnerPartId}, " +
                    $"location=({pin.Location.X.ToMm():0.###},{pin.Location.Y.ToMm():0.###})mm, " +
                    $"length={pin.Length.ToMm():0.###}mm, orientation={pin.Orientation}, " +
                    $"showName={pin.ShowName}, showDesignator={pin.ShowDesignator}");
            }
        }
    }
    else if (libraryPath.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase))
    {
        using var input = File.OpenRead(libraryPath);
        var library = new PcbLibReader().Read(input);
        Console.WriteLine($"PcbLib: components={library.Components.Count}, diagnostics={library.Diagnostics.Count}");
        foreach (var component in library.Components.Cast<PcbComponent>())
        {
            var primitiveSummary = string.Join(",", component.Children
                .GroupBy(primitive => primitive.GetType().Name)
                .OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => $"{group.Key}={group.Count()}"));
            Console.WriteLine(
                $"{component.Name}: pads={component.Pads.Count}, tracks={component.Tracks.Count}, " +
                $"children={component.Children.Count()}, bounds={component.Bounds} [{primitiveSummary}]");
            foreach (var pad in component.Pads.Cast<PcbPad>().OrderBy(pad => pad.Designator, StringComparer.Ordinal))
            {
                Console.WriteLine(
                    $"  pad {pad.Designator}: location=({pad.Location.X.ToMm():0.###},{pad.Location.Y.ToMm():0.###})mm, " +
                    $"size=({pad.SizeTop.X.ToMm():0.###},{pad.SizeTop.Y.ToMm():0.###})mm, " +
                    $"rotation={pad.Rotation:0.###}, holeType={pad.HoleType}, " +
                    $"holeSize={pad.HoleSize.ToMm():0.###}mm, " +
                    $"slotLength={OriginalCircuit.Eda.Primitives.Coord.FromRaw(pad.HoleSlotLength).ToMm():0.###}mm, " +
                    $"holeRotation={pad.HoleRotation:0.###}");
            }
            foreach (var body in component.ComponentBodies.Cast<PcbComponentBody>())
            {
                Console.WriteLine(
                    $"  body: modelId={body.ModelId}, modelName={body.ModelName}, " +
                    $"location=({body.Model2DLocation.X.ToMm():0.###},{body.Model2DLocation.Y.ToMm():0.###})mm, " +
                    $"rotation2d={body.Model2DRotation:0.###}, " +
                    $"rotation3d=({body.Model3DRotX:0.###},{body.Model3DRotY:0.###},{body.Model3DRotZ:0.###}), " +
                    $"dz={body.Model3DDz.ToMm():0.###}mm, height={body.OverallHeight.ToMm():0.###}mm, " +
                    $"embedded={body.ModelEmbed}, bounds={body.Bounds}");
            }
        }
        foreach (var model in library.Models.Cast<PcbModel>())
        {
            Console.WriteLine(
                $"model: id={model.Id}, name={model.Name}, embedded={model.IsEmbedded}, " +
                $"rotation=({model.RotationX:0.###},{model.RotationY:0.###},{model.RotationZ:0.###}), " +
                $"dz={OriginalCircuit.Eda.Primitives.Coord.FromRaw(model.Dz).ToMm():0.###}mm, " +
                $"stepChars={model.StepData?.Length ?? 0}");
        }
    }
    else if (libraryPath.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
    {
        using var input = File.OpenRead(libraryPath);
        var document = new SchDocReader().Read(input);
        Console.WriteLine($"SchDoc: components={document.Components.Count}, diagnostics={document.Diagnostics.Count}");
        foreach (var component in document.Components.Cast<SchComponent>())
        {
            Console.WriteLine(
                $"{component.LibReference}: designator={component.DesignatorPrefix}, " +
                $"pins={component.Pins.Count}, implementations={component.Implementations.Count}");
            foreach (var implementation in component.Implementations.Cast<SchImplementation>())
            {
                Console.WriteLine(
                    $"  implementation: name={implementation.ModelName}, type={implementation.ModelType}, " +
                    $"current={implementation.IsCurrent}, inaccessible={implementation.IsNotAccessible}, " +
                    $"files={string.Join(",", implementation.DataFileEntities)}");
            }
        }
    }
    else
    {
        Console.Error.WriteLine("仅支持 .SchLib、.PcbLib 或 .SchDoc。");
        return 2;
    }

    return 0;
}

if (args is ["--component-properties", var documentPath] && File.Exists(documentPath) &&
    documentPath.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
{
    using var input = File.OpenRead(documentPath);
    var document = new SchDocReader().Read(input);
    foreach (var component in document.Components.Cast<SchComponent>())
    {
        Console.WriteLine($"--- {component.LibReference} ---");
        foreach (var property in component.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public)
                     .OrderBy(property => property.Name, StringComparer.Ordinal))
        {
            try
            {
                var value = property.GetValue(component);
                if (value is null || value is string || value.GetType().IsValueType)
                {
                    Console.WriteLine($"{property.Name}={value}");
                }
            }
            catch
            {
                // Diagnostic enumeration must not fail because of a lazy property.
            }
        }
    }

    return 0;
}

if (args is ["--implementation-properties", var implementationDocumentPath] && File.Exists(implementationDocumentPath) &&
    implementationDocumentPath.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
{
    using var input = File.OpenRead(implementationDocumentPath);
    var document = new SchDocReader().Read(input);
    foreach (var component in document.Components.Cast<SchComponent>())
    {
        Console.WriteLine($"--- {component.LibReference} ({component.UniqueId}) ---");
        foreach (var implementation in component.Implementations.Cast<SchImplementation>())
        {
            foreach (var property in implementation.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public)
                         .OrderBy(property => property.Name, StringComparer.Ordinal))
            {
                try
                {
                    var value = property.GetValue(implementation);
                    if (value is null || value is string || value.GetType().IsValueType)
                    {
                        Console.WriteLine($"{property.Name}={value}");
                    }
                }
                catch
                {
                    // Diagnostic enumeration must not fail because of a lazy property.
                }
            }
        }
    }

    return 0;
}

if (args is ["--stream", var streamLibraryPath, var streamPath] && File.Exists(streamLibraryPath))
{
    using var root = RootStorage.OpenRead(streamLibraryPath, StorageModeFlags.None);
    using var stream = OpenStream(root, streamPath);
    using var output = new MemoryStream();
    stream.CopyTo(output);
    var bytes = output.ToArray();
    Console.WriteLine($"length={bytes.Length}");
    Console.WriteLine(Convert.ToHexString(bytes.AsSpan(0, Math.Min(128, bytes.Length))));
    Console.WriteLine(System.Text.Encoding.ASCII.GetString(bytes).Replace('\0', '·'));
    return 0;
}

if (args is ["--stream-search", var searchLibraryPath, var searchStreamPath, var needle] && File.Exists(searchLibraryPath))
{
    using var root = RootStorage.OpenRead(searchLibraryPath, StorageModeFlags.None);
    using var stream = OpenStream(root, searchStreamPath);
    using var output = new MemoryStream();
    stream.CopyTo(output);
    var text = System.Text.Encoding.ASCII.GetString(output.ToArray()).Replace('\0', ' ');
    var index = text.IndexOf(needle, StringComparison.Ordinal);
    if (index < 0)
    {
        Console.WriteLine("not found");
        return 1;
    }

    var start = Math.Max(0, index - 500);
    var length = Math.Min(text.Length - start, needle.Length + 1_000);
    Console.WriteLine(text.Substring(start, length));
    return 0;
}

if (args.Length != 1 || !File.Exists(args[0]))
{
    Console.Error.WriteLine("用法: Lcsc2Ad.CfbInspector [--read] <CFB 文件路径>");
    return 2;
}

Inspect(args[0]);
return 0;

static void Inspect(string path)
{
    Console.WriteLine($"--- {path} ---");
    using var root = RootStorage.OpenRead(path, StorageModeFlags.None);
    Visit(root, "/");
}

static void Visit(Storage storage, string path)
{
    foreach (var entry in storage.EnumerateEntries())
    {
        var entryType = Read(entry, "Type") ?? Read(entry, "EntryType") ?? "Unknown";
        var name = Read(entry, "Name") ?? "<unnamed>";
        var length = Read(entry, "Length") ?? Read(entry, "Size") ?? "";
        var entryPath = path + name;
        Console.WriteLine($"{entryType}\t{length}\t{entryPath}");
        if (string.Equals(entryType, "Storage", StringComparison.OrdinalIgnoreCase))
        {
            Visit(storage.OpenStorage(name), entryPath + "/");
        }
    }
}

static string? Read(object source, string propertyName) =>
    source.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public)?.GetValue(source)?.ToString();

static CfbStream OpenStream(Storage root, string path)
{
    var segments = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
    if (segments.Length == 0)
    {
        throw new ArgumentException("流路径不能为空。", nameof(path));
    }

    Storage storage = root;
    for (var index = 0; index < segments.Length - 1; index++)
    {
        storage = storage.OpenStorage(segments[index]);
    }

    return storage.OpenStream(segments[^1]);
}

static ComponentRecord CreateFixture() => new()
{
    Source = "fixture",
    SourcePartId = "CFB-1",
    ManufacturerPartNumber = "CFB-TEST",
    Manufacturer = "LCSC2AD",
    Name = "CFB test component",
    PackageName = "CFB-SO2",
    ModelVersion = "fixture",
    ContentHash = "fixture",
    Symbol = new SymbolModel(
    [
        new SymbolPin("1", "VIN", new PointUm(-5_000, 1_000), 2_500, PinOrientation.Right),
        new SymbolPin("2", "GND", new PointUm(5_000, -1_000), 2_500, PinOrientation.Left)
    ],
    [],
    [new GraphicRectangle(new PointUm(-2_500, 2_500), new PointUm(2_500, -2_500))],
    new BoundingBoxUm(-5_000, -2_500, 5_000, 2_500)),
    Footprint = new FootprintModel(
    [
        new PadModel("1", new PointUm(-1_000, 0), new SizeUm(1_200, 600), PadKind.SurfaceMount, CorePadShape.Rectangle),
        new PadModel("2", new PointUm(1_000, 0), new SizeUm(1_200, 600), PadKind.SurfaceMount, CorePadShape.Rectangle)
    ],
    [],
    new BoundingBoxUm(-2_000, -1_000, 2_000, 1_000),
    new PointUm(0, 0))
};
