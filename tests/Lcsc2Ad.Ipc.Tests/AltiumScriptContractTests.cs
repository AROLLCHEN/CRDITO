namespace Lcsc2Ad.Ipc.Tests;

public sealed class AltiumScriptContractTests
{
    [Fact]
    public void Bridge_UsesAltiumSpecialFoldersInsteadOfUnsupportedEnvironmentApi()
    {
        var root = FindWorkspaceRoot();
        var script = File.ReadAllText(Path.Combine(root, "altium", "LCSC2ADBridge", "LCSC2ADBridge.pas"));

        Assert.Contains("SpecialFolder_LocalApplicationData", script, StringComparison.Ordinal);
        Assert.DoesNotContain("GetEnvironmentVariable", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BridgeScript_ConsumesSchemaTwoAndUsesValidatedHostLifecycle()
    {
        var root = FindWorkspaceRoot();
        var script = await File.ReadAllTextAsync(Path.Combine(root, "altium", "LCSC2ADBridge", "LCSC2ADBridge.pas"));

        Assert.Contains("LCSC2AD_BRIDGE' + #9 + '2.0", script, StringComparison.Ordinal);
        Assert.Contains("RunHost('claim')", script, StringComparison.Ordinal);
        Assert.Contains("For PollIndex := 1 To 6000 Do", script, StringComparison.Ordinal);
        Assert.Contains("Sleep(10);", script, StringComparison.Ordinal);
        Assert.DoesNotContain("For PollIndex := 1 To 20000000 Do", script, StringComparison.Ordinal);
        Assert.Contains("RunHost('complete --job '", script, StringComparison.Ordinal);
        Assert.Contains("RunHost('fail --job '", script, StringComparison.Ordinal);
        Assert.Contains("CreateNewDocumentFromDocumentKind('SCHLIB')", script, StringComparison.Ordinal);
        Assert.Contains("CreateNewDocumentFromDocumentKind('PCBLIB')", script, StringComparison.Ordinal);
        Assert.Contains("Function AltiumPinOrientation(Value);", script, StringComparison.Ordinal);
        Assert.Contains("RootXUm := RootXUm + LengthUm", script, StringComparison.Ordinal);
        Assert.Contains("RootXUm := RootXUm - LengthUm", script, StringComparison.Ordinal);
        Assert.Contains("RootYUm := RootYUm + LengthUm", script, StringComparison.Ordinal);
        Assert.Contains("RootYUm := RootYUm - LengthUm", script, StringComparison.Ordinal);
        Assert.Contains("Pin.Orientation := AltiumPinOrientation(OrientationText);", script, StringComparison.Ordinal);
        Assert.Contains("Pin.ShowName := True;", script, StringComparison.Ordinal);
        Assert.Contains("Pin.ShowDesignator := True;", script, StringComparison.Ordinal);
        Assert.Contains("eImplementation", script, StringComparison.Ordinal);
        Assert.Contains("library-output", script, StringComparison.Ordinal);
        Assert.Contains("CompletionCode = 'IMPORT_SKIPPED'", script, StringComparison.Ordinal);
        Assert.Contains("CompletionCode = 'IMPORT_IDENTICAL'", script, StringComparison.Ordinal);
        Assert.Contains("Procedure PrepareProjectValidation;", script, StringComparison.Ordinal);
        Assert.Contains("RunHost('latest')", script, StringComparison.Ordinal);
        Assert.Contains("ProjectLines.Add('NetlistSinglePinNets=0');", script, StringComparison.Ordinal);
        Assert.DoesNotContain("ProjectLines.Add('NetlistSinglePinNets=1');", script, StringComparison.Ordinal);
        var validationStart = script.IndexOf("Procedure PrepareProjectValidation;", StringComparison.Ordinal);
        var processingStart = script.IndexOf("Procedure ProcessClaimedJob;", StringComparison.Ordinal);
        var validationPlacement = script[validationStart..processingStart];
        Assert.Contains("EnsurePcbLibraryAvailableForPlacement(PcbLibraryPath);", validationPlacement, StringComparison.Ordinal);
        Assert.Contains("AttachPlacedComponentFootprint(PlacedObjectHandle, PcbLibraryPath);", validationPlacement, StringComparison.Ordinal);
        Assert.DoesNotContain("SchServer.SchObjectFactory(ePort", validationPlacement, StringComparison.Ordinal);
        Assert.DoesNotContain("NET_" + "' + Pin.Designator", validationPlacement, StringComparison.Ordinal);
        Assert.True(
            validationPlacement.IndexOf("EnsurePcbLibraryAvailableForPlacement(PcbLibraryPath);", StringComparison.Ordinal) <
            validationPlacement.IndexOf("SchematicDocument.PlaceSchComponent(", StringComparison.Ordinal),
            "验证工程必须在放置前登记 PcbLib。");
        Assert.True(
            validationPlacement.IndexOf("AttachPlacedComponentFootprint(PlacedObjectHandle, PcbLibraryPath);", StringComparison.Ordinal) >
            validationPlacement.IndexOf("SchematicDocument.PlaceSchComponent(", StringComparison.Ordinal),
            "验证工程必须在 AD 创建实现壳后重建封装链接。");
        Assert.Contains("Procedure PlaceSchematicComponent", script, StringComparison.Ordinal);
        Assert.Contains("Procedure RegisterPcbLibraryForPlacement", script, StringComparison.Ordinal);
        Assert.Contains("ProjectDocument := Workspace.DM_FocusedDocument;", script, StringComparison.Ordinal);
        Assert.Contains("Project := ProjectDocument.DM_Project;", script, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "SchematicDocument.FileName",
            script,
            StringComparison.Ordinal);
        Assert.DoesNotContain("Project.DM_AddSourceDocument(PcbPath);", script, StringComparison.Ordinal);
        Assert.Contains("Procedure EnsurePcbLibraryAvailableForPlacement", script, StringComparison.Ordinal);
        Assert.Contains("Procedure EnsurePcbLibraryLoadedForPlacement", script, StringComparison.Ordinal);
        Assert.Contains("Procedure EnsureProjectPcbLibrariesAvailable", script, StringComparison.Ordinal);
        Assert.Contains("IntegratedLibraryManager.InstallLibrary(PcbPath);", script, StringComparison.Ordinal);
        Assert.Contains("PcbDocument := Client.OpenDocument('PCBLIB', PcbPath);", script, StringComparison.Ordinal);
        Assert.Contains("PcbLibrary := PCBServer.GetPCBLibraryByPath(PcbPath);", script, StringComparison.Ordinal);
        Assert.Contains("PcbLib loaded silently for ECO resolution", script, StringComparison.Ordinal);
        Assert.Contains("EnsureProjectPcbLibrariesAvailable(Project);", script, StringComparison.Ordinal);
        Assert.Contains("PcbLib registered silently for placement", script, StringComparison.Ordinal);
        var registerPcbLibraryStart = script.IndexOf("Procedure RegisterPcbLibraryForPlacement", StringComparison.Ordinal);
        var placeSchematicStart = script.IndexOf("Procedure PlaceSchematicComponent", StringComparison.Ordinal);
        var placementRegistration = script[registerPcbLibraryStart..placeSchematicStart];
        Assert.DoesNotContain("Client.CloseDocument(PcbDocument)", placementRegistration, StringComparison.Ordinal);
        Assert.DoesNotContain("Client.ShowDocumentDontFocus(PcbDocument)", placementRegistration, StringComparison.Ordinal);
        Assert.DoesNotContain("ProjectLines.Add('[Document3]');", script, StringComparison.Ordinal);
        Assert.DoesNotContain("ProjectLines.Add('[Document4]');", script, StringComparison.Ordinal);
        Assert.DoesNotContain("RunProcess('IntegratedLibrary:PlaceLibraryComponent')", script, StringComparison.Ordinal);
        Assert.Contains("SchematicDocument.PlaceSchComponent(", script, StringComparison.Ordinal);
        Assert.Contains("Procedure AttachPlacedComponentFootprint", script, StringComparison.Ordinal);
        Assert.Contains("PlacedComponent.RemoveSchImplementation(ImplementationObject);", script, StringComparison.Ordinal);
        Assert.Contains("ReplacementImplementation := PlacedComponent.AddSchImplementation;", script, StringComparison.Ordinal);
        Assert.Contains("ReplacementImplementation.AddDataFileLink(FootprintName, PcbPath, 'PCBLIB');", script, StringComparison.Ordinal);
        Assert.Contains("AttachPlacedComponentFootprint(PlacedComponent, PcbPath);", script, StringComparison.Ordinal);
        Assert.Contains("Procedure AnnotateGeneratedSchematicComponents", script, StringComparison.Ordinal);
        Assert.Contains("AnnotateGeneratedSchematicComponents(SchematicDocument);", script, StringComparison.Ordinal);
        Assert.Contains("Component.Designator.Text := Candidate;", script, StringComparison.Ordinal);
        Assert.Contains("Procedure RefreshPlacementProject", script, StringComparison.Ordinal);
        Assert.Contains("PlacementProject.DM_Compile", script, StringComparison.Ordinal);
        Assert.Contains("RefreshPlacementProject;", script, StringComparison.Ordinal);
        Assert.Contains("PlacedComponent.Selection := True;", script, StringComparison.Ordinal);
        Assert.Contains("RunProcess('Sch:MoveSelectedObjects');", script, StringComparison.Ordinal);
        Assert.Contains("PlacedUnitCount := PlacedComponent.PartCount;", script, StringComparison.Ordinal);
        Assert.Contains("For UnitIndex := 2 To PlacedUnitCount Do", script, StringComparison.Ordinal);
        Assert.Contains("PlacedComponent.CurrentPartID := UnitIndex;", script, StringComparison.Ordinal);
        Assert.Contains("PlacedComponent.Designator.Text := SharedDesignator;", script, StringComparison.Ordinal);
        Assert.Contains("interactive-placement-begin; unit=", script, StringComparison.Ordinal);
        Assert.Contains("Placed verified component in current SchDoc", script, StringComparison.Ordinal);
        Assert.Contains("PlaceSchematicAfterImport", script, StringComparison.Ordinal);
        Assert.Contains("ModelLink.AddDataFileLink(FootprintName, PcbPath, 'PCBLIB');", script, StringComparison.Ordinal);
        Assert.DoesNotContain("RelinkSchematicFootprint(CachedSchematicPath, CachedPcbPath);", script, StringComparison.Ordinal);
        Assert.DoesNotContain("RelinkSchematicFootprint(FinalSchematicPath, FinalPcbPath);", script, StringComparison.Ordinal);
        Assert.Contains("complete-existing --job", script, StringComparison.Ordinal);
        Assert.Contains("reuse-existing-libraries", script, StringComparison.Ordinal);
        Assert.Contains("Component.ValidateImplementationsCurrentState;", script, StringComparison.Ordinal);
        Assert.Contains("Pad.Mode := ePadMode_Simple;", script, StringComparison.Ordinal);
        Assert.Contains("Pad.ReValidateSizeShape;", script, StringComparison.Ordinal);
        var layerIndex = script.IndexOf("Pad.Layer := eTopLayer;", StringComparison.Ordinal);
        var modeIndex = script.IndexOf("Pad.Mode := ePadMode_Simple;", StringComparison.Ordinal);
        var shapeIndex = script.IndexOf("Pad.TopShape := PadShape(Field(Line, 7));", StringComparison.Ordinal);
        Assert.True(layerIndex >= 0 && modeIndex > layerIndex && shapeIndex > modeIndex,
            "Pad layer and simple stack must be selected before assigning the active copper shape.");
        Assert.Contains("Pad.MidShape := Pad.TopShape;", script, StringComparison.Ordinal);
        Assert.Contains("Pad.BotShape := Pad.TopShape;", script, StringComparison.Ordinal);
        Assert.Contains("LIBRARY_SOURCE", script, StringComparison.Ordinal);
        Assert.Contains("stage-prebuilt", script, StringComparison.Ordinal);
        Assert.Contains("Copy(CompleteResult, 1, 7) <> 'STAGED' + #9", script, StringComparison.Ordinal);
        Assert.DoesNotContain("Copy(CompleteResult, 1, 8) <> 'STAGED' + #9", script, StringComparison.Ordinal);
        Assert.Contains("PcbLib contains ", script, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "Client.ShowDocument(Document);\r\n    Document.Focus;\r\n    CurrentPhase := 'validate-schlib-access';",
            script,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "Client.ShowDocument(Document);\r\n    Document.Focus;\r\n    CurrentPhase := 'validate-pcblib-access';",
            script,
            StringComparison.Ordinal);
        Assert.Contains("'Advanced Schematic binary'", script, StringComparison.Ordinal);
        Assert.Contains("'PCB Binary Files'", script, StringComparison.Ordinal);
        Assert.Contains("If Not FileExists(SchematicDocumentPath)", script, StringComparison.Ordinal);
        Assert.Contains("If Not FileExists(PcbDocumentPath)", script, StringComparison.Ordinal);
        Assert.Contains("Procedure NormalizeProjectValidationPcb;", script, StringComparison.Ordinal);
        Assert.Contains("Procedure VerifyProjectValidation;", script, StringComparison.Ordinal);
        Assert.Contains("eViolationObject", script, StringComparison.Ordinal);
        Assert.Contains("DRC_VIOLATION_COUNT", script, StringComparison.Ordinal);
        Assert.Contains("PCB_MAPPED_PAD_COUNT", script, StringComparison.Ordinal);
        Assert.Contains("PCB_UNMAPPED_PAD_COUNT", script, StringComparison.Ordinal);
        Assert.Contains("EXPECTED_PIN_COUNT", script, StringComparison.Ordinal);
        Assert.Contains("EXPECTED_PAD_COUNT", script, StringComparison.Ordinal);
        Assert.Contains("MappedPadCount = NetCount", script, StringComparison.Ordinal);
        Assert.Contains("If NetCount = 0 Then", script, StringComparison.Ordinal);
        Assert.Contains("UnmappedPadCount = ExpectedValidationPadCount", script, StringComparison.Ordinal);
        Assert.Contains("UnmappedPadCount = ExpectedValidationPinCount - NetCount", script, StringComparison.Ordinal);
        Assert.Contains("PadCount = ExpectedValidationPadCount", script, StringComparison.Ordinal);
        Assert.DoesNotContain("PadCount = 2", script, StringComparison.Ordinal);
        Assert.DoesNotContain("PadCount <> 2", script, StringComparison.Ordinal);
        Assert.Contains("DrcResultText := 'PENDING'", script, StringComparison.Ordinal);
        Assert.Contains("Design Rule Check - ", script, StringComparison.Ordinal);
        Assert.Contains("Violations Detected : 0", script, StringComparison.Ordinal);
        Assert.Contains("DRC_REPORT_PATH", script, StringComparison.Ordinal);
        Assert.Contains("project-validation-drc-report", script, StringComparison.Ordinal);
        Assert.Contains("SCHEMATIC_ACTIVE_UNIT_PIN_COUNT", script, StringComparison.Ordinal);
        Assert.Contains("DrcResultText := 'PASS'", script, StringComparison.Ordinal);
        Assert.Contains("Function ResolveProjectValidationBoard;", script, StringComparison.Ordinal);
        Assert.Contains("GetPCBBoardByPath", script, StringComparison.Ordinal);
        Assert.Contains("latest-pcb.txt", script, StringComparison.Ordinal);
        Assert.Contains("LCSC2AD_PROJECT_VALIDATION", script, StringComparison.Ordinal);
        Assert.True(
            script.IndexOf("CompletionCode = 'IMPORT_IDENTICAL'", StringComparison.Ordinal) <
            script.IndexOf("CurrentPhase := 'validate-final-schlib'", StringComparison.Ordinal),
            "Identical imports must terminate before comparing the retained library with staged output.");
    }

    [Fact]
    public async Task PlacementExtension_IsResidentAndUsesApplicationIdlePolling()
    {
        var root = FindWorkspaceRoot();
        var extension = await File.ReadAllTextAsync(Path.Combine(
            root,
            "altium",
            "LCSC2ADPlacementExtension",
            "LCSC2ADPlacementServerModule.cs"));
        var manifest = await File.ReadAllTextAsync(Path.Combine(
            root,
            "altium",
            "LCSC2ADPlacementExtension",
            "LCSC2ADPlacement.ins"));

        Assert.Contains("protected override void ApplicationIdleImpl()", extension, StringComparison.Ordinal);
        Assert.Contains("TryProcessPendingPlacement();", extension, StringComparison.Ordinal);
        Assert.DoesNotContain("System.Windows.Forms.Timer", extension, StringComparison.Ordinal);
        Assert.DoesNotContain("_pollTimer", extension, StringComparison.Ordinal);
        Assert.Contains("_client.LastActiveDocumentOfType(\"SCH\")", extension, StringComparison.Ordinal);
        Assert.Contains("_client.ShowDocument(lastSchematic);", extension, StringComparison.Ordinal);
        Assert.Contains("ActivateHostWindow();", extension, StringComparison.Ordinal);
        Assert.Contains("FocusActiveSchematicView();", extension, StringComparison.Ordinal);
        Assert.Contains("view.SetFocus();", extension, StringComparison.Ordinal);
        Assert.Contains("SetForegroundWindow", extension, StringComparison.Ordinal);
        Assert.Contains("var pendingJob = FindPendingPlacementJob();", extension, StringComparison.Ordinal);
        Assert.DoesNotContain("SnapshotPlacementJobs", extension, StringComparison.Ordinal);
        Assert.DoesNotContain("_ignoredExistingJobs", extension, StringComparison.Ordinal);
        Assert.Contains("SystemExtension   = True", manifest, StringComparison.Ordinal);
    }

    private static string FindWorkspaceRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LCSC2AD.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("找不到工作区根目录。");
    }
}
