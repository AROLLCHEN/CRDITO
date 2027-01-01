namespace Lcsc2Ad.Ipc.Tests;

public sealed class AltiumScriptContractTests
{
    [Fact]
    public void CompactPickup_ConfinesFallbackToTheSameTaskSheetAndCanvas()
    {
        var pickup = new CSharpPlugin.CompactPickup("job1", @"C:\A\Sheet.SchDoc", (IntPtr)12, 48054600, 59249000);
        Assert.True(pickup.Matches("job1", @"c:\a\sheet.schdoc", (IntPtr)12));
        Assert.Equal((48054600, 59249000), (pickup.X, pickup.Y));
        Assert.False(pickup.Matches("job2", @"C:\A\Sheet.SchDoc", (IntPtr)12));
        Assert.False(pickup.Matches("job1", @"C:\B\Sheet.SchDoc", (IntPtr)12));
        Assert.False(pickup.Matches("job1", @"C:\A\Sheet.SchDoc", (IntPtr)13));
        Assert.False(pickup.Matches("job1", @"C:\A\Sheet.SchDoc", IntPtr.Zero));
        pickup.Update(10, 15);
        Assert.Equal((10, 15), (pickup.X, pickup.Y));
    }

    [Fact]
    public void DevelopmentBridgePublishIsSelfContained()
    {
        var root = FindWorkspaceRoot();
        var script = File.ReadAllText(Path.Combine(root, "scripts", "install-dev-bridge.ps1"));

        Assert.Contains("--self-contained true", script, StringComparison.Ordinal);
        Assert.DoesNotContain("--self-contained false", script, StringComparison.Ordinal);
    }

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
        Assert.Contains("Procedure UseActiveProjectLibraryRoot;", script, StringComparison.Ordinal);
        Assert.Contains("RecordKind(Line) = 'OUTPUT_PAIR'", script, StringComparison.Ordinal);
        Assert.Contains("TextEquals(Project.DM_ProjectFullPath, TargetProjectPath)", script, StringComparison.Ordinal);
        Assert.Contains("FinalSchematicPath := TargetRoot + '\\' + TargetSchematicName;", script, StringComparison.Ordinal);
        Assert.Contains("FinalPcbPath := TargetRoot + '\\' + TargetPcbName;", script, StringComparison.Ordinal);
        Assert.Contains("If LowerCase(ExtractFileExt(ProjectPath)) <> '.prjpcb' Then Exit;", script, StringComparison.Ordinal);
        Assert.Contains("UseActiveProjectLibraryRoot;", script, StringComparison.Ordinal);
        Assert.Contains("' --library-root ' + QuoteArg(TargetRoot)", script, StringComparison.Ordinal);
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
        Assert.Contains("Pin.ShowName := BooleanField(Field(SchematicDisplayLine, 3));", script, StringComparison.Ordinal);
        Assert.Contains("Pin.ShowDesignator := BooleanField(Field(SchematicDisplayLine, 4));", script, StringComparison.Ordinal);
        Assert.Contains("Component.Designator.IsHidden := Not BooleanField(Field(SchematicDisplayLine, 1));", script, StringComparison.Ordinal);
        Assert.Contains("Component.Comment.IsHidden := Not BooleanField(Field(SchematicDisplayLine, 2));", script, StringComparison.Ordinal);
        Assert.Contains("eImplementation", script, StringComparison.Ordinal);
        Assert.Contains("library-output", script, StringComparison.Ordinal);
        Assert.Contains("'PREBUILT_VALIDATED'", script, StringComparison.Ordinal);
        Assert.Contains("ReusePublishedLibraries := TextEquals(Field(Line, 1), 'PUBLISHED');", script, StringComparison.Ordinal);
        Assert.Contains("RunHost('complete-existing --job '", script, StringComparison.Ordinal);
        Assert.Contains("CurrentPhase := 'reuse-published-libraries';", script, StringComparison.Ordinal);
        Assert.Contains("PrebuiltLibrariesDirectlyValidated := TextEquals(Field(Line, 1), 'PREBUILT_VALIDATED');", script, StringComparison.Ordinal);
        Assert.Contains("If Not PrebuiltLibrariesDirectlyValidated Then", script, StringComparison.Ordinal);
        Assert.Contains("CRDITO direct read-back validation accepted; skipping duplicate AD library traversal.", script, StringComparison.Ordinal);
        var publishRelease = script[
            script.IndexOf("CurrentPhase := 'release-unified-library-handles';", StringComparison.Ordinal)..script.IndexOf("CurrentPhase := 'publish-libraries';", StringComparison.Ordinal)];
        Assert.Contains("DetachUnifiedLibrariesBeforePublish(", publishRelease, StringComparison.Ordinal);
        Assert.True(
            publishRelease.IndexOf("DetachUnifiedLibrariesBeforePublish(", StringComparison.Ordinal) <
            publishRelease.IndexOf("CloseDocumentAtPath(FinalSchematicPath);", StringComparison.Ordinal),
            "Project references must be detached before unified library documents are closed.");
        Assert.Contains("UninstallPcbLibraryCache(FinalPcbPath);", publishRelease, StringComparison.Ordinal);
        Assert.DoesNotContain("Sleep(1000);", publishRelease, StringComparison.Ordinal);
        Assert.Contains("If UsePrebuiltLibraries And Not PrebuiltLibrariesDirectlyValidated Then", script);
        Assert.Contains("RunHost('complete-prebuilt --job '", script);
        Assert.Contains("WriteLog('BridgeHost failed: ' + Result)", script);
        Assert.Contains("FinalSchematicPath + '; pcblib=' + FinalPcbPath);", publishRelease, StringComparison.Ordinal);
        var directlyValidatedPlacement = script.IndexOf(
            "CRDITO direct read-back validation accepted; skipping duplicate AD library traversal.",
            StringComparison.Ordinal);
        var finalValidation = script.IndexOf("CurrentPhase := 'validate-final-schlib'", StringComparison.Ordinal);
        Assert.True(
            directlyValidatedPlacement >= 0 && directlyValidatedPlacement < finalValidation,
            "已严格回读校验的预生成库必须在最终 AD 遍历前直接进入放置；普通导入仍执行最终校验。");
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
        Assert.Contains("Function PlaceAdditionalSchematicComponent", script, StringComparison.Ordinal);
        Assert.Contains("RecordKind(Line) = 'CONTINUOUS_PLACEMENT'", script, StringComparison.Ordinal);
        Assert.Contains("While True Do", script, StringComparison.Ordinal);
        Assert.Contains("Procedure RemoveCancelledPlacedComponent", script, StringComparison.Ordinal);
        Assert.Contains("Procedure FinishCancelledPlacement", script, StringComparison.Ordinal);
        Assert.Contains("Procedure WritePlacementState", script, StringComparison.Ordinal);
        Assert.Contains("Function HasPlacementCancellation", script, StringComparison.Ordinal);
        Assert.Contains("Placement cancelled before bridge processing", script, StringComparison.Ordinal);
        var automaticPlacementStart = script.IndexOf("Procedure AutoPlacePendingComponents;", StringComparison.Ordinal);
        Assert.True(automaticPlacementStart >= 0);
        var automaticPlacement = script[automaticPlacementStart..];
        Assert.DoesNotContain("ClearPlacementCancellation;", automaticPlacement, StringComparison.Ordinal);
        Assert.Contains("WritePlacementState('CANCELLED');", script, StringComparison.Ordinal);
        Assert.Contains("WritePlacementState('COMPLETED');", script, StringComparison.Ordinal);
        Assert.Contains("If StateText = 'INSERTED' Then StatePath := StatePath + '.inserted';", script);
        var confirmed = script.IndexOf("WritePlacementState('INSERTED');", StringComparison.Ordinal);
        Assert.True(confirmed > script.IndexOf("CommitPlacedComponent(SchematicDocument, PlacedComponent);",
            script.IndexOf("Procedure PlaceSchematic", StringComparison.Ordinal), StringComparison.Ordinal));
        Assert.True(confirmed < script.IndexOf("If ContinuousPlacement Then", StringComparison.Ordinal));
        Assert.Contains("RecordKind(Line) = 'ESC_ACTION'", script, StringComparison.Ordinal);
        Assert.Contains("DeletePlacedComponentOnEscape := TextEquals", script, StringComparison.Ordinal);
        Assert.Contains("SchematicDocument.RemoveSchObject(PlacedComponent);", script, StringComparison.Ordinal);
        Assert.DoesNotContain("SchematicDocument.RemoveSchComponent(PlacedComponent);", script, StringComparison.Ordinal);
        var cancellationRemovalStart = script.IndexOf(
            "Procedure RemoveCancelledPlacedComponent", StringComparison.Ordinal);
        var cancellationRemovalEnd = script.IndexOf(
            "{ Places only after", cancellationRemovalStart, StringComparison.Ordinal);
        var cancellationRemoval = script[cancellationRemovalStart..cancellationRemovalEnd];
        Assert.DoesNotContain("SchematicDocument.Modified := True;", cancellationRemoval, StringComparison.Ordinal);
        Assert.Contains("PlacedComponent.Selection := False;", cancellationRemoval, StringComparison.Ordinal);
        Assert.Contains("FinishCancelledPlacement(SchematicDocument, PlacedComponent);", script, StringComparison.Ordinal);
        Assert.Contains("Procedure RegisterUnifiedLibrariesForPlacement", script, StringComparison.Ordinal);
        Assert.Contains("ProjectDocument := Workspace.DM_FocusedDocument;", script, StringComparison.Ordinal);
        Assert.Contains("Project := ProjectDocument.DM_Project;", script, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "SchematicDocument.FileName",
            script,
            StringComparison.Ordinal);
        Assert.Contains("Procedure ReloadUnifiedLibrariesForPlacement", script, StringComparison.Ordinal);
        Assert.Contains("ReloadUnifiedLibrariesForPlacement(Project, SchematicPath, PcbPath);", script, StringComparison.Ordinal);
        Assert.DoesNotContain("Project.DM_AddSourceDocument(SchematicPath);", script, StringComparison.Ordinal);
        Assert.DoesNotContain("Project.DM_AddSourceDocument(PcbPath);", script, StringComparison.Ordinal);
        Assert.DoesNotContain("AddStringParameter('Action', 'RefreshProjectView');", script, StringComparison.Ordinal);
        Assert.DoesNotContain("RunProcess('WorkspaceManager:Configure');", script, StringComparison.Ordinal);
        Assert.Contains("Procedure RemoveUnifiedLibrariesFromProject", script, StringComparison.Ordinal);
        Assert.Contains("Detached replaceable unified library from project", script, StringComparison.Ordinal);
        Assert.Contains("without project sources", script, StringComparison.Ordinal);
        var reloadStart = script.IndexOf("Procedure ReloadUnifiedLibrariesForPlacement", StringComparison.Ordinal);
        var registerStart = script.IndexOf("Procedure RegisterUnifiedLibrariesForPlacement", StringComparison.Ordinal);
        var cacheReload = script[reloadStart..registerStart];
        Assert.Contains("CloseDocumentAtPath(SchematicPath);", cacheReload, StringComparison.Ordinal);
        Assert.Contains("CloseDocumentAtPath(PcbPath);", cacheReload, StringComparison.Ordinal);
        Assert.Contains("UninstallPcbLibraryCache(PcbPath);", cacheReload, StringComparison.Ordinal);
        Assert.Contains("RemoveUnifiedLibrariesFromProject(Project, SchematicPath, PcbPath);", cacheReload, StringComparison.Ordinal);
        Assert.DoesNotContain("Project.DM_AddSourceDocument", cacheReload, StringComparison.Ordinal);
        Assert.Contains("Procedure EnsurePcbLibraryAvailableForPlacement", script, StringComparison.Ordinal);
        Assert.Contains("Procedure EnsurePcbLibraryLoadedForPlacement", script, StringComparison.Ordinal);
        Assert.Contains("Function IsPcbLibraryReadyForReuse", script, StringComparison.Ordinal);
        Assert.Contains("Procedure ReuseUnifiedLibrariesForPlacement", script, StringComparison.Ordinal);
        Assert.Contains("Procedure UninstallPcbLibraryCache", script, StringComparison.Ordinal);
        Assert.Contains("Function IsLegacyGeneratedLibraryPath", script, StringComparison.Ordinal);
        Assert.Contains("Procedure RemoveLegacyGeneratedLibrariesFromProject", script, StringComparison.Ordinal);
        Assert.Contains("IntegratedLibraryManager.InstallLibrary(PcbPath);", script, StringComparison.Ordinal);
        Assert.Contains("IntegratedLibraryManager.UnInstallLibrary(PcbPath);", script, StringComparison.Ordinal);
        Assert.Contains("Procedure RefreshInstalledLibraryIndex;", script, StringComparison.Ordinal);
        Assert.Contains("AddStringParameter('AllLibraries', 'True');", script, StringComparison.Ordinal);
        Assert.Contains("RunProcess('IntegratedLibrary:RefreshInstalledLibraries');", script, StringComparison.Ordinal);
        Assert.Contains("RefreshInstalledLibraryIndex;", script, StringComparison.Ordinal);
        Assert.Contains("PcbDocument := Client.OpenDocument('PCBLIB', PcbPath);", script, StringComparison.Ordinal);
        Assert.Contains("PcbLibrary := PCBServer.GetPCBLibraryByPath(PcbPath);", script, StringComparison.Ordinal);
        Assert.Contains("PcbLib loaded silently for ECO resolution", script, StringComparison.Ordinal);
        Assert.Contains("RemoveLegacyGeneratedLibrariesFromProject(Project, SchematicPath, PcbPath);", script, StringComparison.Ordinal);
        Assert.Contains("Project.DM_RemoveSourceDocument(ProjectSourcePath);", script, StringComparison.Ordinal);
        Assert.DoesNotContain("EnsureProjectPcbLibrariesAvailable(Project);", script, StringComparison.Ordinal);
        Assert.Contains("Unified libraries registered for placement", script, StringComparison.Ordinal);
        var reuseRegistrationStart = script.IndexOf("Procedure ReuseUnifiedLibrariesForPlacement", StringComparison.Ordinal);
        var normalRegistrationStart = script.IndexOf("Procedure RegisterUnifiedLibrariesForPlacement", StringComparison.Ordinal);
        var reuseRegistration = script[reuseRegistrationStart..normalRegistrationStart];
        Assert.Contains("RemoveUnifiedLibrariesFromProject(Project, SchematicPath, PcbPath);", reuseRegistration, StringComparison.Ordinal);
        Assert.Contains("If IsPcbLibraryReadyForReuse(PcbPath) Then", reuseRegistration, StringComparison.Ordinal);
        Assert.Contains("skipped available-library reinstall and index refresh", reuseRegistration, StringComparison.Ordinal);
        Assert.Contains("EnsurePcbLibraryAvailableForPlacement(PcbPath);", reuseRegistration, StringComparison.Ordinal);
        Assert.DoesNotContain("ReloadUnifiedLibrariesForPlacement", reuseRegistration, StringComparison.Ordinal);
        var registerPcbLibraryStart = script.IndexOf("Procedure RegisterUnifiedLibrariesForPlacement", StringComparison.Ordinal);
        var placeSchematicStart = script.IndexOf("Procedure PlaceSchematicComponent", StringComparison.Ordinal);
        var placementRegistration = script[registerPcbLibraryStart..placeSchematicStart];
        Assert.Contains("If ReusePublishedLibraries Then", placementRegistration, StringComparison.Ordinal);
        Assert.Contains("ReuseUnifiedLibrariesForPlacement(Project, SchematicPath, PcbPath)", placementRegistration, StringComparison.Ordinal);
        Assert.True(
            placementRegistration.IndexOf("ReloadUnifiedLibrariesForPlacement(Project, SchematicPath, PcbPath);", StringComparison.Ordinal) <
            placementRegistration.IndexOf("EnsurePcbLibraryAvailableForPlacement(PcbPath);", StringComparison.Ordinal),
            "The project library cache must be invalidated before the PcbLib is loaded for placement.");
        Assert.DoesNotContain("Client.CloseDocument(PcbDocument)", placementRegistration, StringComparison.Ordinal);
        Assert.DoesNotContain("Client.ShowDocumentDontFocus(PcbDocument)", placementRegistration, StringComparison.Ordinal);
        var closeDocumentStart = script.IndexOf("Procedure CloseDocumentAtPath", placeSchematicStart, StringComparison.Ordinal);
        var interactivePlacement = script[placeSchematicStart..closeDocumentStart];
        Assert.Contains("If PlacementSchematicDocument = Nil Then", interactivePlacement, StringComparison.Ordinal);
        Assert.Contains("placement-target-kept-active", interactivePlacement, StringComparison.Ordinal);
        Assert.Equal(
            1,
            interactivePlacement.Split("Client.ShowDocument(SchematicDocument);", StringSplitOptions.None).Length - 1);
        var availableStart = script.IndexOf("Procedure EnsurePcbLibraryAvailableForPlacement", StringComparison.Ordinal);
        var uninstallStart = script.IndexOf("Procedure UninstallPcbLibraryCache", StringComparison.Ordinal);
        var availableRegistration = script[availableStart..uninstallStart];
        var freeDocument = availableRegistration.IndexOf("TextEquals(PlacementProject.DM_ProjectFullPath, 'Free Documents')", StringComparison.Ordinal);
        Assert.Contains("PrebuiltLibrariesDirectlyValidated Or ReusePublishedLibraries", availableRegistration);
        Assert.True(freeDocument > availableRegistration.IndexOf("RefreshInstalledLibraryIndex;", StringComparison.Ordinal));
        Assert.True(availableRegistration.IndexOf("EnsurePcbLibraryLoadedForPlacement(PcbPath);", StringComparison.Ordinal) > freeDocument);
        Assert.True(
            availableRegistration.IndexOf("IntegratedLibraryManager.InstallLibrary(PcbPath);", StringComparison.Ordinal) <
            availableRegistration.IndexOf("RefreshInstalledLibraryIndex;", StringComparison.Ordinal),
            "The installed-library index must be refreshed after the replacement PcbLib is installed.");
        Assert.True(
            availableRegistration.IndexOf("RefreshInstalledLibraryIndex;", StringComparison.Ordinal) <
            availableRegistration.IndexOf("EnsurePcbLibraryLoadedForPlacement(PcbPath);", StringComparison.Ordinal),
            "The refreshed installed-library index must be visible before PCBServer loads the PcbLib.");
        Assert.DoesNotContain("ProjectLines.Add('[Document3]');", script, StringComparison.Ordinal);
        Assert.DoesNotContain("ProjectLines.Add('[Document4]');", script, StringComparison.Ordinal);
        Assert.DoesNotContain("RunProcess('IntegratedLibrary:PlaceLibraryComponent')", script, StringComparison.Ordinal);
        Assert.Contains("SchematicDocument.PlaceSchComponent(", script, StringComparison.Ordinal);
        Assert.Contains("Procedure AttachPlacedComponentFootprint", script, StringComparison.Ordinal);
        Assert.Contains("PlacedComponent.RemoveSchImplementation(ImplementationObject);", script, StringComparison.Ordinal);
        Assert.Contains("ReplacementImplementation := PlacedComponent.AddSchImplementation;", script, StringComparison.Ordinal);
        Assert.Contains("ReplacementImplementation.AddDataFileLink(ExtractFileName(PcbPath), PcbPath, 'PCBLIB');", script, StringComparison.Ordinal);
        Assert.Contains("ReplacementImplementation.DatafileLinkCount < 1", script, StringComparison.Ordinal);
        Assert.Contains("Procedure RepairGeneratedFootprintLinks(SchematicDocument; PcbPath);", script, StringComparison.Ordinal);
        Assert.Contains("TextEquals(ImplementationObject.Description, 'LCSC2AD generated footprint')", script, StringComparison.Ordinal);
        Assert.Contains("RepairGeneratedFootprintLinks(SchematicDocument, PcbPath);", script, StringComparison.Ordinal);
        Assert.Contains("AttachPlacedComponentFootprint(PlacedComponent, PcbPath);", script, StringComparison.Ordinal);
        Assert.Contains("Function UnannotatedDesignator(DesignatorText);", script, StringComparison.Ordinal);
        Assert.Contains("SharedDesignator := UnannotatedDesignator(PlacedComponent.Designator.Text);", script, StringComparison.Ordinal);
        Assert.Contains("PlacedComponent.Designator.Text := SharedDesignator;", script, StringComparison.Ordinal);
        Assert.Contains("Kept generated schematic component unannotated", script, StringComparison.Ordinal);
        Assert.DoesNotContain("Procedure AnnotateGeneratedSchematicComponent", script, StringComparison.Ordinal);
        Assert.DoesNotContain("TargetComponent.Designator.Text := Candidate;", script, StringComparison.Ordinal);
        Assert.DoesNotContain("Pos('Generated from EasyEDA symbol', Component.ComponentDescription)", script, StringComparison.Ordinal);
        Assert.Contains("SchematicDocument.Notify_FullUpdate;", script, StringComparison.Ordinal);
        Assert.DoesNotContain("Placement project cache refresh deferred", script, StringComparison.Ordinal);
        Assert.DoesNotContain("PlacementProject.DM_Compile", script, StringComparison.Ordinal);
        Assert.DoesNotContain("PlacementProject.DM_RefreshInWorkspaceForm", script, StringComparison.Ordinal);
        Assert.Equal(3, script.Split("CommitPlacedComponent(SchematicDocument, PlacedComponent);", StringSplitOptions.None).Length - 1);
        Assert.Equal(3, script.Split('\n').Count(line => line.Trim() == "NotifyPlacementChange(SchematicDocument);"));
        var follow = script[script.IndexOf("Function FollowCompactComponent", StringComparison.Ordinal)..
            script.IndexOf("Function PlaceAdditionalSchematicComponent", StringComparison.Ordinal)];
        var order = new[] { "RunProcess('LCSC2ADPlacement:FollowPlacementCursor')", "If Not HasPlacementCursor Then Raise",
            "SchServer.ProcessControl.PreProcess", "SCHM_BeginModify", "PlacedComponent.MoveToXY(",
            "SCHM_EndModify", "SchServer.ProcessControl.PostProcess" };
        var positions = order.Select(item => follow.IndexOf(item, StringComparison.Ordinal)).ToArray();
        Assert.All(positions, p => Assert.True(p >= 0));
        Assert.Equal(positions.Order(), positions);
        Assert.Contains("If AnchoredPlacement Then", interactivePlacement, StringComparison.Ordinal);
        Assert.Contains("anchored-placement-complete", interactivePlacement, StringComparison.Ordinal);
        Assert.Contains("PlacementCursorX + MilsToCoord(1000 * (UnitIndex - 1))", interactivePlacement, StringComparison.Ordinal);
        Assert.Contains("PlacedComponent.Selection := True;", script, StringComparison.Ordinal);
        Assert.Contains("RunProcess('Sch:MoveSelectedObjects');", script, StringComparison.Ordinal);
        Assert.DoesNotContain("PlacedComponent.MoveToXY(MilsToCoord(4000), MilsToCoord(3000));", script, StringComparison.Ordinal);
        Assert.Contains("Procedure LoadPlacementCursor", script, StringComparison.Ordinal);
        Assert.Contains("RunProcess('LCSC2ADPlacement:RefreshPlacementCursor');", script, StringComparison.Ordinal);
        Assert.Contains("If Not RefreshCompactAnchor Then Exit;", interactivePlacement, StringComparison.Ordinal);
        Assert.Contains("RunProcess('LCSC2ADPlacement:FollowPlacementCursor');", script, StringComparison.Ordinal);
        Assert.Equal(3, script.Split("If Not FollowCompactComponent(SchematicDocument, PlacedComponent)", StringSplitOptions.None).Length - 1);
        Assert.Contains("If CompactCanvasPlacement And SupportsCompactFollow Then", interactivePlacement);
        Assert.Contains("PlacedComponent.MoveToXY(PlacementCursorX, PlacementCursorY);", script, StringComparison.Ordinal);
        Assert.DoesNotContain("GetViewState", interactivePlacement, StringComparison.Ordinal);
        Assert.DoesNotContain("SetViewState", interactivePlacement, StringComparison.Ordinal);
        Assert.Contains("SchematicDocument.LockViewUpdate;", interactivePlacement, StringComparison.Ordinal);
        Assert.Contains("SchematicDocument.UnLockViewUpdate;", interactivePlacement, StringComparison.Ordinal);
        Assert.True(
            interactivePlacement.IndexOf("SchematicDocument.LockViewUpdate;", StringComparison.Ordinal) <
            interactivePlacement.IndexOf("SchematicDocument.PlaceSchComponent(", StringComparison.Ordinal),
            "View painting must be locked before AD creates the component at its temporary library origin.");
        Assert.True(
            interactivePlacement.IndexOf("PlacedComponent.MoveToXY(PlacementCursorX, PlacementCursorY);", StringComparison.Ordinal) <
            interactivePlacement.IndexOf("SchematicDocument.UnLockViewUpdate;", StringComparison.Ordinal),
            "The component must be anchored before view painting is unlocked.");
        Assert.Contains("LCSC2AD\\placement-cursor", script, StringComparison.Ordinal);
        Assert.Contains("PlacedUnitCount := PlacedComponent.PartCount;", script, StringComparison.Ordinal);
        Assert.Contains("For UnitIndex := 2 To PlacedUnitCount Do", script, StringComparison.Ordinal);
        Assert.Contains("PlacedComponent.CurrentPartID := UnitIndex;", script, StringComparison.Ordinal);
        Assert.Contains("PlacedComponent.Designator.Text := SharedDesignator;", script, StringComparison.Ordinal);
        Assert.Contains("interactive-placement-begin; unit=", script, StringComparison.Ordinal);
        Assert.Contains("Placed verified component in current SchDoc", script, StringComparison.Ordinal);
        Assert.Contains("PlaceSchematicAfterImport", script, StringComparison.Ordinal);
        Assert.Contains("ModelLink.AddDataFileLink(ExtractFileName(PcbPath), PcbPath, 'PCBLIB');", script, StringComparison.Ordinal);
        Assert.Contains("ModelLink.DatafileLinkCount < 1", script, StringComparison.Ordinal);
        Assert.DoesNotContain("RelinkSchematicFootprint(CachedSchematicPath, CachedPcbPath);", script, StringComparison.Ordinal);
        Assert.DoesNotContain("RelinkSchematicFootprint(FinalSchematicPath, FinalPcbPath);", script, StringComparison.Ordinal);
        Assert.Contains("CloseDocumentAtPath(FinalSchematicPath);", script, StringComparison.Ordinal);
        Assert.Contains("CloseDocumentAtPath(FinalPcbPath);", script, StringComparison.Ordinal);
        Assert.Contains("Reopened SchLib does not contain component", script, StringComparison.Ordinal);
        Assert.Contains("Footprint := NamedFootprint;", script, StringComparison.Ordinal);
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
        var idleStart = extension.IndexOf("protected override void ApplicationIdleImpl()", StringComparison.Ordinal);
        var idleEnd = extension.IndexOf("private void TryProcessPendingPlacement()", idleStart, StringComparison.Ordinal);
        var idleBody = extension[idleStart..idleEnd];
        Assert.Contains("EnsureSchematicCanvasSubclass();", idleBody, StringComparison.Ordinal);
        Assert.Contains("InstallMouseHook();", idleBody, StringComparison.Ordinal);
        Assert.Contains("InstallKeyboardHook();", idleBody, StringComparison.Ordinal);
        var constructorStart = extension.IndexOf("public PluginServerModule(", StringComparison.Ordinal);
        var constructorEnd = extension.IndexOf("protected override IServerDocument NewDocumentInstance", constructorStart, StringComparison.Ordinal);
        var constructorBody = extension[constructorStart..constructorEnd];
        Assert.DoesNotContain("InstallMouseHook();", constructorBody, StringComparison.Ordinal);
        Assert.Contains("TryProcessPendingPlacement();", extension, StringComparison.Ordinal);
        Assert.Contains("Keep this job armed until", extension, StringComparison.Ordinal);
        Assert.DoesNotContain("ClearActivePlacementCancellation", extension, StringComparison.Ordinal);
        Assert.Contains("SchematicDoubleClickLifetime", extension, StringComparison.Ordinal);
        Assert.Contains("ArmedScanInterval", extension, StringComparison.Ordinal);
        Assert.Contains("IsAutomaticPlacementReady()", extension, StringComparison.Ordinal);
        Assert.Contains("ArmPlacementJob(pendingJob);", extension, StringComparison.Ordinal);
        Assert.Contains("TryConsumeRecentSchematicClick(", extension, StringComparison.Ordinal);
        Assert.Contains("TryGetLiveCanvasPoint(out canvasClickPoint)", extension, StringComparison.Ordinal);
        Assert.Contains("TryGetSchematicLocation(point, out var x, out var y)", extension, StringComparison.Ordinal);
        Assert.Contains("Command Name = 'RefreshPlacementCursor'", manifest, StringComparison.Ordinal);
        Assert.Contains("Command Name = 'FollowPlacementCursor'", manifest);
        Assert.Contains("sheet.ChooseLocationInteractively(ref location", extension);
        Assert.Contains("part.GetState_UniqueId() != uid", extension);
        Assert.Contains("part.MoveToXY(x, y)", extension);
        Assert.Contains("message == WmMouseMove", extension);
        Assert.Contains("using (var hover = new HoverSampler(canvas))", extension);
        Assert.Contains("KillTimer(Handle, TimerId)", extension);
        Assert.Contains("_canvas != _subclassedCanvasWindow", extension);
        Assert.Contains("finally { _followMouse = null; }", extension);
        Assert.Contains("File.GetLastWriteTimeUtc(bridgePath)", extension, StringComparison.Ordinal);
        Assert.Contains("placement job armed; waiting for a SchDoc canvas double-click after", extension, StringComparison.Ordinal);
        Assert.Contains("SetWindowsHookEx", extension, StringComparison.Ordinal);
        Assert.Contains("WhKeyboardLl", extension, StringComparison.Ordinal);
        Assert.Contains("OnKeyboardHook", extension, StringComparison.Ordinal);
        Assert.Contains("Esc cancellation hook installed", extension, StringComparison.Ordinal);
        Assert.Contains("GetMessage(out message", extension, StringComparison.Ordinal);
        Assert.Contains("GetModuleHandle(null)", extension, StringComparison.Ordinal);
        Assert.Contains("schematic click hook installed", extension, StringComparison.Ordinal);
        Assert.Contains("WmLButtonDown", extension, StringComparison.Ordinal);
        Assert.Contains("WmLButtonDblClk", extension, StringComparison.Ordinal);
        Assert.Contains("LlmhfInjected", extension, StringComparison.Ordinal);
        Assert.Contains("TryGetPhysicalMouseClick(data, out var point)", extension, StringComparison.Ordinal);
        Assert.Contains("TryGetSchematicCanvasPoint(point, out var canvasPoint, out var canvasWindow)", extension, StringComparison.Ordinal);
        Assert.Contains("TryRegisterSchematicCanvasDoubleClick", extension, StringComparison.Ordinal);
        Assert.Contains("GetDoubleClickTime()", extension, StringComparison.Ordinal);
        Assert.Contains("GetSystemMetrics(SmCxDoubleClk)", extension, StringComparison.Ordinal);
        Assert.Contains("schematic canvas double-click captured", extension, StringComparison.Ordinal);
        Assert.Contains("schematic canvas double-click consumed", extension, StringComparison.Ordinal);
        Assert.DoesNotContain("TryCaptureSchematicClickFromButtonState", extension, StringComparison.Ordinal);
        Assert.DoesNotContain("GetAsyncKeyState", extension, StringComparison.Ordinal);
        Assert.DoesNotContain("_leftButtonReleasedAfterArm", extension, StringComparison.Ordinal);
        Assert.Contains("ClientToSCHLocation", extension, StringComparison.Ordinal);
        Assert.Contains("WritePlacementCursor(jobPath, cursorX, cursorY);", extension, StringComparison.Ordinal);
        var refresh = extension[extension.IndexOf("private void RefreshPlacementCursor", StringComparison.Ordinal)..
            extension.IndexOf("private void ProcessPendingPlacement", StringComparison.Ordinal)];
        Assert.Contains("File.Exists(GetPlacementCancellationPath(job))", refresh);
        Assert.Contains("!IsAutomaticPlacementReady()", refresh);
        Assert.Contains("!pickup.Matches(", refresh);
        Assert.Contains("WritePlacementCursor(job, pickup.X, pickup.Y, true);", refresh);
        Assert.True(refresh.IndexOf("TryGetLiveCanvasPoint", StringComparison.Ordinal) <
            refresh.IndexOf("WritePlacementCursor(job, pickup.X", StringComparison.Ordinal));
        Assert.Contains("\"placement-cursor\"", extension, StringComparison.Ordinal);
        Assert.Contains("Marshal.PtrToStructure<MsllHookStruct>(data)", extension, StringComparison.Ordinal);
        Assert.Contains("SchematicCanvasWindowClass = \"SchView\"", extension, StringComparison.Ordinal);
        Assert.Contains("FindVisibleSchematicCanvasWindow()", extension, StringComparison.Ordinal);
        Assert.Contains("EnumChildWindows", extension, StringComparison.Ordinal);
        Assert.Contains("SetWindowLongPtr", extension, StringComparison.Ordinal);
        Assert.Contains("CallWindowProc", extension, StringComparison.Ordinal);
        Assert.Contains("OnSchematicCanvasWindowProc", extension, StringComparison.Ordinal);
        Assert.Contains("SchView canvas message listener attached", extension, StringComparison.Ordinal);
        Assert.Contains("FindSchematicCanvasWindow(clickedWindow)", extension, StringComparison.Ordinal);
        Assert.Contains("GetWindowClassName(window)", extension, StringComparison.Ordinal);
        Assert.Contains("GetParent(window)", extension, StringComparison.Ordinal);
        Assert.DoesNotContain("CanvasTopInset", extension, StringComparison.Ordinal);
        Assert.DoesNotContain("CanvasSideInset", extension, StringComparison.Ordinal);
        Assert.DoesNotContain("CanvasBottomInset", extension, StringComparison.Ordinal);
        Assert.Contains("WindowFromPoint(screenPoint)", extension, StringComparison.Ordinal);
        Assert.Contains("GetAncestor(canvasWindow, GaRoot)", extension, StringComparison.Ordinal);
        Assert.Contains("hostProcessId != (uint)_hostProcessId", extension, StringComparison.Ordinal);
        Assert.Contains("ScreenToClient(canvasWindow, ref canvasClientPoint)", extension, StringComparison.Ordinal);
        Assert.Contains("IsCurrentApplicationForeground()", extension, StringComparison.Ordinal);
        Assert.Contains("GetForegroundWindow", extension, StringComparison.Ordinal);
        Assert.Contains("FailedDispatchRetryPeriod", extension, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "TryGetPhysicalMouseClick(data, out var point) &&\n                IsCurrentApplicationForeground()",
            extension,
            StringComparison.Ordinal);
        Assert.DoesNotContain("WaitForCompletedPlacement", extension, StringComparison.Ordinal);
        Assert.DoesNotContain("Thread.Sleep", extension, StringComparison.Ordinal);
        Assert.DoesNotContain("System.Windows.Forms.Timer", extension, StringComparison.Ordinal);
        Assert.DoesNotContain("_pollTimer", extension, StringComparison.Ordinal);
        Assert.Contains("_client.LastActiveDocumentOfType(\"SCH\")", extension, StringComparison.Ordinal);
        Assert.Contains("_client.ShowDocument(lastSchematic);", extension, StringComparison.Ordinal);
        Assert.Contains("ActivateHostWindow();", extension, StringComparison.Ordinal);
        Assert.Contains("FocusActiveSchematicView();", extension, StringComparison.Ordinal);
        Assert.Contains("view.SetFocus();", extension, StringComparison.Ordinal);
        var manualFocusGuard = extension.IndexOf("if (!canvasClickPoint.HasValue)", StringComparison.Ordinal);
        var cursorAnchor = extension.IndexOf("if (canvasClickPoint.HasValue &&", manualFocusGuard, StringComparison.Ordinal);
        var guardedFocus = extension[manualFocusGuard..cursorAnchor];
        Assert.Contains("ActivateHostWindow();", guardedFocus, StringComparison.Ordinal);
        Assert.Contains("FocusActiveSchematicView();", guardedFocus, StringComparison.Ordinal);
        Assert.Contains("SetForegroundWindow", extension, StringComparison.Ordinal);
        Assert.Contains("if (IsIconic(handle))", extension, StringComparison.Ordinal);
        Assert.Contains("ShowWindow(handle, ShowWindowRestore);", extension, StringComparison.Ordinal);
        Assert.DoesNotContain("ShowWindow(handle, ShowWindowNormal);", extension, StringComparison.Ordinal);
        Assert.Contains("IsUserBridgeCurrent(commonHost, userHost)", extension, StringComparison.Ordinal);
        Assert.Contains("File.GetLastWriteTimeUtc(userHost) > File.GetLastWriteTimeUtc(commonHost)", extension, StringComparison.Ordinal);
        var dispatchStart = extension.IndexOf("private void DispatchBridge", StringComparison.Ordinal);
        var ensureBridgeStart = extension.IndexOf("private static void EnsurePerUserBridgeHost", StringComparison.Ordinal);
        var dispatchBridge = extension[dispatchStart..ensureBridgeStart];
        Assert.True(
            dispatchBridge.IndexOf("Environment.SpecialFolder.LocalApplicationData", StringComparison.Ordinal) <
            dispatchBridge.IndexOf("Environment.SpecialFolder.CommonApplicationData", StringComparison.Ordinal),
            "The runtime bridge must prefer the per-user updated copy before the installed fallback.");
        Assert.Contains("var pendingJob = FindPendingPlacementJob();", extension, StringComparison.Ordinal);
        Assert.DoesNotContain("SnapshotPlacementJobs", extension, StringComparison.Ordinal);
        Assert.DoesNotContain("_ignoredExistingJobs", extension, StringComparison.Ordinal);
        Assert.Contains("SystemExtension   = True", manifest, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AppActivation_PreservesVisibleAltiumWindowState()
    {
        var root = FindWorkspaceRoot();
        var activator = await File.ReadAllTextAsync(Path.Combine(
            root,
            "src",
            "Lcsc2Ad.App",
            "AltiumWindowActivator.cs"));

        Assert.Contains("if (IsIconic(target))", activator, StringComparison.Ordinal);
        Assert.Contains("ShowWindowAsync(target, ShowWindowRestore);", activator, StringComparison.Ordinal);
        var minimizedGuard = activator.IndexOf("if (IsIconic(target))", StringComparison.Ordinal);
        var foregroundActivation = activator.IndexOf("SetForegroundWindow(target)", minimizedGuard, StringComparison.Ordinal);
        var guardedRestore = activator[minimizedGuard..foregroundActivation];
        Assert.Contains("ShowWindowAsync(target, ShowWindowRestore);", guardedRestore, StringComparison.Ordinal);
    }

    private static string FindWorkspaceRoot([System.Runtime.CompilerServices.CallerFilePath] string testSource = "")
    {
        var directory = new DirectoryInfo(Path.GetDirectoryName(testSource) ?? AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LCSC2AD.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("找不到工作区根目录。");
    }
}
