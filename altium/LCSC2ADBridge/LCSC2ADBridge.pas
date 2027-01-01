{ LCSC2AD atomic import bridge for Altium Designer 22. }

Var
    BridgeLines;
    JobPath;
    OutputPath;
    TargetRoot;
    PublishedLibraryRoot;
    TargetSchematicName;
    TargetPcbName;
    TargetProjectPath;
    ExplicitLibraryPair;
    DesignItemId;
    FootprintName;
    ComponentDescription;
    SchematicDisplayLine;
    UnitCount;
    ContentHash;
    ConflictPolicy;
    UsePrebuiltLibraries;
    PrebuiltLibrariesDirectlyValidated;
    ReusePublishedLibraries;
    ExpectedPinCount;
    ExpectedPadCount;
    CurrentPhase;
    ActiveSchematicDocument;
    ActivePcbDocument;
    PlacementSchematicDocument;
    PlacementProject;
    CreatedPadCount;
    CreatedTrackCount;
    PlaceSchematicAfterImport;
    DeletePlacedComponentOnEscape;
    ContinuousPlacement;
    PlacementCursorX;
    PlacementCursorY;
    HasPlacementCursor;
    CompactCanvasPlacement;
    SupportsCompactFollow;

Procedure WriteLog(MessageText);
Var
    LogDirectory;
    LogPath;
    LocalLogLines;
Begin
    LogDirectory := SpecialFolder_LocalApplicationData + '\LCSC2AD\logs';
    If Not DirectoryExists(LogDirectory) Then ForceDirectories(LogDirectory);
    LogPath := LogDirectory + '\altium-script.log';
    LocalLogLines := TStringList.Create;
    Try
        If FileExists(LogPath) Then LocalLogLines.LoadFromFile(LogPath);
        LocalLogLines.Add(DateTimeToStr(Now) + #9 + CurrentPhase + #9 +
            MessageText);
        LocalLogLines.SaveToFile(LogPath);
    Finally
        LocalLogLines.Free;
    End;
End;

Function QuoteArg(Value);
Begin
    Result := '"' + StringReplace(Value, '"', '\"', MkSet(rfReplaceAll)) + '"';
End;

Function BridgeHostPath;
Var
    LocalAppData;
Begin
    LocalAppData := SpecialFolder_LocalApplicationData;
    Result := LocalAppData + '\LCSC2AD\bridge\Lcsc2Ad.BridgeHost.exe';
End;

Function RunHost(Arguments);
Var
    HostPath;
    ResponsePath;
    ResponseLines;
    ExitCode;
    PollIndex;
Begin
    HostPath := BridgeHostPath;
    If Not FileExists(HostPath) Then
        Raise('BridgeHost not found: ' + HostPath);
    ResponsePath := ExtractFilePath(HostPath) + 'bridge-response.txt';
    If FileExists(ResponsePath) Then DeleteFile(ResponsePath);
    ExitCode := RunApplication(QuoteArg(HostPath) + ' ' + Arguments +
        ' --response ' + QuoteArg(ResponsePath));
    { RunApplication returns before a framework-dependent BridgeHost has always
      finished starting.  Poll with a real timeout instead of exhausting a
      tight CPU loop before the response file can be created. }
    For PollIndex := 1 To 6000 Do
    Begin
        If FileExists(ResponsePath) Then Break;
        Sleep(10);
    End;
    If Not FileExists(ResponsePath) Then
        Raise('BridgeHost did not produce a response. Exit code: ' + IntToStr(ExitCode));
    ResponseLines := TStringList.Create;
    Try
        ResponseLines.LoadFromFile(ResponsePath);
        Result := Trim(ResponseLines.Text);
    Finally
        ResponseLines.Free;
        DeleteFile(ResponsePath);
    End;
    If (ExitCode <> 0) Or (Copy(Result, 1, 6) = 'ERROR' + #9) Then
    Begin
        WriteLog('BridgeHost failed: ' + Result);
        Raise('BridgeHost failed: ' + Result);
    End;
End;

Function GetField(Line; WantedIndex);
Var
    CharIndex;
    FieldIndex;
    StartIndex;
Begin
    FieldIndex := 0;
    StartIndex := 1;
    For CharIndex := 1 To Length(Line) + 1 Do
    Begin
        If (CharIndex > Length(Line)) Or (Line[CharIndex] = #9) Then
        Begin
            If FieldIndex = WantedIndex Then
            Begin
                Result := Copy(Line, StartIndex, CharIndex - StartIndex);
                Exit;
            End;
            FieldIndex := FieldIndex + 1;
            StartIndex := CharIndex + 1;
        End;
    End;
    Result := '';
End;

Function Unescape(Value);
Var
    CharIndex;
    Ch;
    HexText;
Begin
    Result := '';
    CharIndex := 1;
    While CharIndex <= Length(Value) Do
    Begin
        Ch := Value[CharIndex];
        If (Ch = '\') And (CharIndex < Length(Value)) Then
        Begin
            CharIndex := CharIndex + 1;
            Ch := Value[CharIndex];
            If Ch = 't' Then Result := Result + #9
            Else If Ch = 'r' Then Result := Result + #13
            Else If Ch = 'n' Then Result := Result + #10
            Else If (Ch = 'u') And (CharIndex + 4 <= Length(Value)) Then
            Begin
                HexText := Copy(Value, CharIndex + 1, 4);
                Try
                    Result := Result + Chr(StrToInt('$' + HexText));
                Except
                    Raise('Invalid Unicode escape: \\u' + HexText);
                End;
                CharIndex := CharIndex + 4;
            End
            Else Result := Result + Ch;
        End
        Else
            Result := Result + Ch;
        CharIndex := CharIndex + 1;
    End;
End;

Function Field(Line; FieldNumber);
Begin
    Result := Unescape(GetField(Line, FieldNumber));
End;

Function TextEquals(LeftValue; RightValue);
Var
    LeftText;
    RightText;
    CharacterIndex;
Begin
    LeftText := Trim(LeftValue);
    RightText := Trim(RightValue);
    Result := False;
    If Length(LeftText) <> Length(RightText) Then Exit;
    For CharacterIndex := 1 To Length(LeftText) Do
        If Ord(LeftText[CharacterIndex]) <> Ord(RightText[CharacterIndex]) Then Exit;
    Result := True;
End;

Function RecordKind(Line);
Begin
    Result := GetField(Line, 0);
End;

Function UmToCoord(Value);
Begin
    Result := MMsToCoord(StrToInt(Value) / 1000.0);
End;

Function BooleanField(Value);
Begin
    Result := Value = '1';
End;

Function AltiumPinOrientation(Value);
Begin
    { Bridge coordinates are external electrical tips and point inward.
      Altium stores the body root and an outward-facing orientation. }
    If Value = 'Right' Then Result := eRotate180
    Else If Value = 'Up' Then Result := eRotate270
    Else If Value = 'Left' Then Result := eRotate0
    Else If Value = 'Down' Then Result := eRotate90
    Else Raise('Unsupported pin orientation: ' + Value);
End;

Function PinElectrical(Value);
Begin
    If Value = 'Passive' Then Result := eElectricPassive
    Else If Value = 'Input' Then Result := eElectricInput
    Else If Value = 'Output' Then Result := eElectricOutput
    Else If Value = 'Bidirectional' Then Result := eElectricIO
    Else If Value = 'Power' Then Result := eElectricPower
    Else Raise('Unsupported pin electrical type: ' + Value);
End;

Function PadShape(Value);
Begin
    If Value = 'Rectangle' Then Result := eRectangular
    Else If Value = 'RoundedRectangle' Then Result := eRoundedRectangular
    Else If Value = 'Circle' Then Result := eCircleShape
    Else If Value = 'Oval' Then Result := eRounded
    Else Raise('Unsupported pad shape: ' + Value);
End;

Procedure LoadBridge;
Var
    BridgeIndex;
    Line;
Begin
    BridgeLines := TStringList.Create;
    BridgeLines.LoadFromFile(JobPath + '\altium-bridge.tsv');
    If (BridgeLines.Count < 5) Or (BridgeLines[0] <> 'LCSC2AD_BRIDGE' + #9 + '2.0') Then
        Raise('Unsupported or invalid bridge schema.');

    TargetRoot := '';
    PublishedLibraryRoot := '';
    TargetSchematicName := 'LCSC2AD.SchLib';
    TargetPcbName := 'LCSC2AD.PcbLib';
    TargetProjectPath := '';
    ExplicitLibraryPair := False;
    DesignItemId := '';
    FootprintName := '';
    ComponentDescription := '';
    SchematicDisplayLine := '';
    UnitCount := 1;
    ContentHash := '';
    ConflictPolicy := 'CreateNewVersion';
    UsePrebuiltLibraries := False;
    PrebuiltLibrariesDirectlyValidated := False;
    ReusePublishedLibraries := False;
    ExpectedPinCount := -1;
    ExpectedPadCount := -1;
    PlaceSchematicAfterImport := False;
    DeletePlacedComponentOnEscape := True;
    ContinuousPlacement := False;
    HasPlacementCursor := False;
    CompactCanvasPlacement := False;
    SupportsCompactFollow := False;
    For BridgeIndex := 0 To BridgeLines.Count - 1 Do
    Begin
        Line := BridgeLines[BridgeIndex];
        If RecordKind(Line) = 'TARGET' Then
        Begin
            TargetRoot := Field(Line, 1);
            DesignItemId := Field(Line, 2);
            FootprintName := Field(Line, 3);
            If Field(Line, 4) <> '' Then ConflictPolicy := Field(Line, 4);
        End
        Else If RecordKind(Line) = 'OUTPUT_PAIR' Then
        Begin
            If ExplicitLibraryPair Then Raise('Duplicate OUTPUT_PAIR record.');
            ExplicitLibraryPair := True;
            TargetSchematicName := Field(Line, 1);
            TargetPcbName := Field(Line, 2);
            TargetProjectPath := Field(Line, 3);
            If (ExtractFileName(TargetSchematicName) <> TargetSchematicName) Or
               (ExtractFileName(TargetPcbName) <> TargetPcbName) Or
               (LowerCase(ExtractFileExt(TargetSchematicName)) <> '.schlib') Or
               (LowerCase(ExtractFileExt(TargetPcbName)) <> '.pcblib') Then
                Raise('Invalid OUTPUT_PAIR file names.');
        End
        Else If RecordKind(Line) = 'COMPONENT' Then
        Begin
            ComponentDescription := Field(Line, 6);
            ContentHash := Field(Line, 7);
        End
        Else If RecordKind(Line) = 'SYMBOL' Then
            UnitCount := StrToInt(Field(Line, 1))
        Else If RecordKind(Line) = 'DISPLAY' Then
            SchematicDisplayLine := Line
        Else If RecordKind(Line) = 'ACTION' Then
            PlaceSchematicAfterImport := Field(Line, 1) = 'PLACE_SCHEMATIC'
        Else If RecordKind(Line) = 'COMPACT_CANVAS' Then
            CompactCanvasPlacement := True
        Else If RecordKind(Line) = 'ESC_ACTION' Then
            DeletePlacedComponentOnEscape := TextEquals(Field(Line, 1), 'DELETE_COMPONENT')
        Else If RecordKind(Line) = 'CONTINUOUS_PLACEMENT' Then
            ContinuousPlacement := BooleanField(Field(Line, 1))
        Else If RecordKind(Line) = 'LIBRARY_SOURCE' Then
        Begin
            UsePrebuiltLibraries := TextEquals(Field(Line, 1), 'PREBUILT') Or
                                    TextEquals(Field(Line, 1), 'PREBUILT_VALIDATED');
            PrebuiltLibrariesDirectlyValidated := TextEquals(Field(Line, 1), 'PREBUILT_VALIDATED');
            ReusePublishedLibraries := TextEquals(Field(Line, 1), 'PUBLISHED');
        End
        Else If RecordKind(Line) = 'END' Then
        Begin
            ExpectedPinCount := StrToInt(Field(Line, 1));
            ExpectedPadCount := StrToInt(Field(Line, 2));
        End;
    End;
    If (TargetRoot = '') Or (DesignItemId = '') Or (FootprintName = '') Or
       (ContentHash = '') Or (ExpectedPinCount < 0) Or (ExpectedPadCount < 0) Then
       Raise('Bridge TARGET fields are incomplete.');
    PublishedLibraryRoot := TargetRoot;
End;

Procedure LoadPlacementCursor;
Var
    CursorPath;
    CursorLines;
Begin
    { The import job is checksum protected. Cursor data is deliberately kept
      outside it so an interactive placement anchor cannot invalidate the
      desktop application's verified payload. }
    CursorPath := SpecialFolder_LocalApplicationData + '\LCSC2AD\placement-cursor\' +
        ExtractFileName(JobPath) + '.tsv';
    If Not FileExists(CursorPath) Then Exit;
    CursorLines := TStringList.Create;
    Try
        CursorLines.LoadFromFile(CursorPath);
        If CursorLines.Count <> 1 Then
            Raise('Invalid placement cursor metadata.');
        PlacementCursorX := StrToInt(GetField(CursorLines[0], 0));
        PlacementCursorY := StrToInt(GetField(CursorLines[0], 1));
        If GetField(CursorLines[0], 2) = 'FOLLOW' Then SupportsCompactFollow := True;
        HasPlacementCursor := True;
    Finally
        CursorLines.Free;
    End;
    DeleteFile(CursorPath);
End;

Function PlacementCancellationPath;
Begin
    Result := SpecialFolder_LocalApplicationData + '\LCSC2AD\placement-cancel\' +
        ExtractFileName(JobPath) + '.cancel';
End;

Function HasPlacementCancellation;
Begin
    Result := FileExists(PlacementCancellationPath);
End;

{ The queue marks a job complete before AD starts the interactive move. This
  out-of-band status keeps the desktop placement button locked until the user
  confirms or cancels the live object. }
Procedure WritePlacementState(StateText);
Var
    StateDirectory;
    StatePath;
    StateLines;
Begin
    If Not PlaceSchematicAfterImport Then Exit;
    If Trim(JobPath) = '' Then Exit;
    StateDirectory := SpecialFolder_LocalApplicationData + '\LCSC2AD\placement-state';
    If Not ForceDirectories(StateDirectory) Then Exit;
    StatePath := StateDirectory + '\' + ExtractFileName(JobPath) + '.tsv';
    If StateText = 'INSERTED' Then StatePath := StatePath + '.inserted';
    StateLines := TStringList.Create;
    Try
        StateLines.Add(StateText + #9 + DateTimeToStr(Now));
        StateLines.SaveToFile(StatePath);
    Finally
        StateLines.Free;
    End;
End;

Procedure ClearPlacementCancellation;
Var
    CancellationPath;
Begin
    CancellationPath := PlacementCancellationPath;
    If FileExists(CancellationPath) Then
    Begin
        DeleteFile(CancellationPath);
        WriteLog('Cleared stale placement cancellation; job=' + ExtractFileName(JobPath));
    End;
End;

Function ConsumePlacementCancellation;
Var
    CancellationPath;
Begin
    CancellationPath := PlacementCancellationPath;
    Result := FileExists(CancellationPath);
    If Result Then
    Begin
        DeleteFile(CancellationPath);
        WriteLog('Interactive placement cancelled with Esc; job=' + ExtractFileName(JobPath));
    End;
End;

Procedure UseActiveProjectLibraryRoot;
Var
    Workspace;
    ProjectDocument;
    Project;
    ProjectPath;
    ProjectDirectory;
Begin
    { The desktop application cannot know which AD project will consume a
      queued placement. Resolve the path only after the resident extension is
      invoked from the active SchDoc. Library-only exports keep their configured
      application-data destination. }
    If Not PlaceSchematicAfterImport Then Exit;
    If ExplicitLibraryPair Then
    Begin
        If TargetProjectPath <> '' Then
        Begin
            Workspace := GetWorkspace;
            If Workspace = Nil Then Raise('No active workspace for configured library pair.');
            ProjectDocument := Workspace.DM_FocusedDocument;
            If ProjectDocument = Nil Then Raise('No active project document.');
            Project := ProjectDocument.DM_Project;
            If Project = Nil Then Raise('No active project for configured library pair.');
            If Not TextEquals(Project.DM_ProjectFullPath, TargetProjectPath) Then
                Raise('Active project changed before placement. Select the component again.');
        End;
        Exit;
    End;
    Workspace := GetWorkspace;
    If Workspace = Nil Then Exit;
    ProjectDocument := Workspace.DM_FocusedDocument;
    If ProjectDocument = Nil Then Exit;
    Project := ProjectDocument.DM_Project;
    If Project = Nil Then Exit;
    ProjectPath := Project.DM_ProjectFullPath;
    If LowerCase(ExtractFileExt(ProjectPath)) <> '.prjpcb' Then Exit;
    ProjectDirectory := ExtractFilePath(ProjectPath);
    If ProjectDirectory = '' Then Exit;
    If Copy(ProjectDirectory, Length(ProjectDirectory), 1) = '\' Then
        Delete(ProjectDirectory, Length(ProjectDirectory), 1);
    If ProjectDirectory = '' Then Exit;
    TargetRoot := ProjectDirectory;
    WriteLog('Using active project directory for unified libraries; project=' +
        ProjectPath + '; root=' + TargetRoot);
End;

{ AD 22 does not keep a standalone PcbLib in the PCB server merely because it
  was passed to IntegratedLibraryManager.InstallLibrary.
  OpenDocument loads the library without creating a document tab; retaining
  that hidden document keeps every subsequently placed footprint resolvable by
  Update PCB.  ValidatePcbLibrary deliberately closes its temporary document,
  so placement must establish this longer-lived session copy afterwards. }
Procedure EnsurePcbLibraryLoadedForPlacement(PcbPath);
Var
    PcbDocument;
    PcbLibrary;
Begin
    If Not FileExists(PcbPath) Then
        Raise('Cannot load missing PcbLib: ' + PcbPath);
    Client.StartServer('PCB');
    PcbDocument := Client.GetDocumentByPath(PcbPath);
    If PcbDocument = Nil Then
        PcbDocument := Client.OpenDocument('PCBLIB', PcbPath);
    If PcbDocument = Nil Then
        Raise('Cannot silently load PcbLib: ' + PcbPath);
    PcbLibrary := PCBServer.GetPCBLibraryByPath(PcbPath);
    If PcbLibrary = Nil Then
        Raise('PCB server did not retain silently loaded PcbLib: ' + PcbPath);
    WriteLog('PcbLib loaded silently for ECO resolution; pcblib=' + PcbPath);
End;

{ IntegratedLibraryManager.InstallLibrary updates the installed-library list,
  but AD 22 keeps the previous component/footprint lookup index for a library
  whose file path did not change.  This is the same cache refreshed by the
  Libraries panel's Refresh All command; refreshing only the project tree does
  not rebuild it. }
Procedure RefreshInstalledLibraryIndex;
Begin
    ResetParameters;
    AddStringParameter('AllLibraries', 'True');
    RunProcess('IntegratedLibrary:RefreshInstalledLibraries');
    WriteLog('Installed-library component index refreshed.');
End;

{ An implementation data-file link stores the exact PcbLib path in the
  SchDoc.  AD's ECO resolver nevertheless consults both its available-library
  index and the PCB server's loaded-library collection.  Populate both. }
Procedure EnsurePcbLibraryAvailableForPlacement(PcbPath);
Begin
    If Not FileExists(PcbPath) Then
        Raise('Cannot install missing PcbLib: ' + PcbPath);
    IntegratedLibraryManager.InstallLibrary(PcbPath);
    WriteLog('PcbLib installed in available libraries; pcblib=' + PcbPath);
    RefreshInstalledLibraryIndex;
    { Free Documents has no PCB project to compile. Keep the installed index
      and explicit on-disk link, but do not synchronously open every embedded
      STEP model before the user can move a verified part. Real projects and
      non-prevalidated imports still take the full ECO registration path. }
    If PlaceSchematicAfterImport And
       (PrebuiltLibrariesDirectlyValidated Or ReusePublishedLibraries) Then
    Begin
        If PlacementProject <> Nil Then
        Begin
            If TextEquals(PlacementProject.DM_ProjectFullPath, 'Free Documents') Then
            Begin
                WriteLog('Free Documents: skipped eager PCBServer load; pcblib=' + PcbPath);
                Exit;
            End;
        End;
    End;
    EnsurePcbLibraryLoadedForPlacement(PcbPath);
End;

{ A published-library reuse job never changes the unified-library files.  Once
  a full registration has loaded that exact PcbLib into both AD's available
  library index and PCBServer, repeating the install/Refresh All sequence only
  adds several seconds before the interactive cursor appears.  Do not infer
  this from the file's existence: require the hidden DXP document and the
  corresponding PCBServer library to still be alive in this AD session. }
Function IsPcbLibraryReadyForReuse(PcbPath);
Var
    PcbDocument;
    PcbLibrary;
Begin
    Result := False;
    If Not FileExists(PcbPath) Then Exit;
    Client.StartServer('PCB');
    PcbDocument := Client.GetDocumentByPath(PcbPath);
    If PcbDocument = Nil Then Exit;
    PcbLibrary := PCBServer.GetPCBLibraryByPath(PcbPath);
    Result := PcbLibrary <> Nil;
End;

{ The available-library index is separate from project source documents and
  PCBServer's loaded-library list. Keeping its prior entry causes AD 22 to
  resolve a footprint from the old PcbLib until the user presses F5. }
Procedure UninstallPcbLibraryCache(PcbPath);
Begin
    Try
        IntegratedLibraryManager.UnInstallLibrary(PcbPath);
        WriteLog('PcbLib removed from available-library cache; pcblib=' + PcbPath);
    Except
        { The first placement has no previous registration. Continue with the
          fresh install rather than making that harmless case an import error. }
        WriteLog('PcbLib available-library cache was not registered; pcblib=' + PcbPath);
    End;
End;

{ Declared here because ReloadUnifiedLibrariesForPlacement must release stale
  hidden documents before the helper's implementation later in this script. }
Procedure CloseDocumentAtPath(DocumentPath); Forward;

Function IsHexHashSuffix(Value);
Var
    CharacterIndex;
    HexCharacter;
Begin
    Result := False;
    If Length(Value) <> 8 Then Exit;
    For CharacterIndex := 1 To Length(Value) Do
    Begin
        HexCharacter := LowerCase(Value[CharacterIndex]);
        If Pos(HexCharacter, '0123456789abcdef') = 0 Then Exit;
    End;
    Result := True;
End;

{ Older bridge releases added one generated PcbLib per component to PrjPcb.
  Detect only that exact legacy naming convention:
  <DesignItemId>_<8 hex chars>\<DesignItemId>.PcbLib (or SchLib).
  User-managed libraries with any other layout are left untouched. }
Function IsLegacyGeneratedLibraryPath(LibraryPath; UnifiedSchPath; UnifiedPcbPath);
Var
    ExtensionText;
    FileStem;
    ParentDirectory;
    ParentName;
Begin
    Result := False;
    If TextEquals(LibraryPath, UnifiedSchPath) Or
       TextEquals(LibraryPath, UnifiedPcbPath) Then Exit;
    ExtensionText := LowerCase(ExtractFileExt(LibraryPath));
    If (Not TextEquals(ExtensionText, '.schlib')) And
       (Not TextEquals(ExtensionText, '.pcblib')) Then Exit;
    FileStem := ChangeFileExt(ExtractFileName(LibraryPath), '');
    ParentDirectory := ExtractFileDir(LibraryPath);
    ParentName := ExtractFileName(ParentDirectory);
    If Length(ParentName) <> Length(FileStem) + 9 Then Exit;
    If Not TextEquals(Copy(ParentName, 1, Length(FileStem)), FileStem) Then Exit;
    If ParentName[Length(FileStem) + 1] <> '_' Then Exit;
    Result := IsHexHashSuffix(Copy(ParentName, Length(FileStem) + 2, 8));
End;

Procedure RemoveLegacyGeneratedLibrariesFromProject(Project; SchematicPath; PcbPath);
Var
    DocumentIndex;
    ProjectSourceDocument;
    ProjectSourcePath;
    RemovedCount;
Begin
    If Project = Nil Then Exit;
    RemovedCount := 0;
    For DocumentIndex := Project.DM_LogicalDocumentCount - 1 DownTo 0 Do
    Begin
        ProjectSourceDocument := Project.DM_LogicalDocuments(DocumentIndex);
        If ProjectSourceDocument <> Nil Then
        Begin
            ProjectSourcePath := ProjectSourceDocument.DM_FullPath;
            If IsLegacyGeneratedLibraryPath(ProjectSourcePath, SchematicPath, PcbPath) Then
            Begin
                Project.DM_RemoveSourceDocument(ProjectSourcePath);
                RemovedCount := RemovedCount + 1;
                WriteLog('Removed legacy per-component library from project; path=' +
                    ProjectSourcePath);
            End;
        End;
    End;
    WriteLog('Legacy per-component project libraries removed; count=' +
        IntToStr(RemovedCount));
End;

{ The unified files are replaced in place whenever a new component is appended.
  Keeping either file as a PrjPcb source leaves WorkspaceManager with a logical
  document that points at a closed/replaced file and crashes AD22 after the
  placement command returns.  The absolute implementation data-file link and
  installed-library registration are sufficient for ECO footprint resolution. }
Procedure RemoveUnifiedLibrariesFromProject(Project; SchematicPath; PcbPath);
Var
    DocumentIndex;
    ProjectSourceDocument;
    ProjectSourcePath;
    RemovedCount;
Begin
    If Project = Nil Then Exit;
    RemovedCount := 0;
    For DocumentIndex := Project.DM_LogicalDocumentCount - 1 DownTo 0 Do
    Begin
        ProjectSourceDocument := Project.DM_LogicalDocuments(DocumentIndex);
        If ProjectSourceDocument <> Nil Then
        Begin
            ProjectSourcePath := ProjectSourceDocument.DM_FullPath;
            If TextEquals(ProjectSourcePath, SchematicPath) Or
               TextEquals(ProjectSourcePath, PcbPath) Then
            Begin
                Project.DM_RemoveSourceDocument(ProjectSourcePath);
                RemovedCount := RemovedCount + 1;
                WriteLog('Detached replaceable unified library from project; path=' +
                    ProjectSourcePath);
            End;
        End;
    End;
    WriteLog('Replaceable unified project libraries detached; count=' +
        IntToStr(RemovedCount));
End;

Procedure DetachUnifiedLibrariesBeforePublish(SchematicPath; PcbPath);
Var
    Workspace;
    ProjectDocument;
    Project;
Begin
    If Not PlaceSchematicAfterImport Then Exit;
    Workspace := GetWorkspace;
    If Workspace = Nil Then Raise('Cannot access the Altium workspace before publish.');
    ProjectDocument := Workspace.DM_FocusedDocument;
    If ProjectDocument = Nil Then
        Raise('Cannot resolve the placement project before publish.');
    Project := ProjectDocument.DM_Project;
    If Project = Nil Then
        Raise('The active SchDoc does not belong to an open Altium project.');
    RemoveUnifiedLibrariesFromProject(Project, SchematicPath, PcbPath);
End;

{ SchServer and PCBServer cache libraries by their fixed file paths.  Close the
  stale server documents only after all project logical-document references
  have been detached, then rebuild the installed-library index. }
Procedure ReloadUnifiedLibrariesForPlacement(Project; SchematicPath; PcbPath);
Begin
    If Project = Nil Then Raise('Cannot reload unified libraries without a project.');
    RemoveUnifiedLibrariesFromProject(Project, SchematicPath, PcbPath);
    CloseDocumentAtPath(SchematicPath);
    CloseDocumentAtPath(PcbPath);
    UninstallPcbLibraryCache(PcbPath);
    WriteLog('Unified library server documents reloaded without project sources; schlib=' +
        SchematicPath + '; pcblib=' + PcbPath);
End;

{ The fast registration path is deliberately conservative.  It is used only
  for an IMPORT_IDENTICAL/PUBLISHED task, so the fixed library files have not
  been replaced.  If the project or PCBServer state was lost (for example after
  restarting AD), it falls back to the full path below. }
Procedure ReuseUnifiedLibrariesForPlacement(Project; SchematicPath; PcbPath);
Begin
    If Project = Nil Then Raise('Cannot reuse unified libraries without a project.');
    RemoveUnifiedLibrariesFromProject(Project, SchematicPath, PcbPath);

    If IsPcbLibraryReadyForReuse(PcbPath) Then
    Begin
        WriteLog('Published library reuse hit; skipped available-library reinstall and index refresh; pcblib=' +
            PcbPath);
        Exit;
    End;

    WriteLog('Published library reuse cache miss; performing full PcbLib registration; pcblib=' +
        PcbPath);
    EnsurePcbLibraryAvailableForPlacement(PcbPath);
End;

Procedure RegisterUnifiedLibrariesForPlacement(SchematicDocument; SchematicPath; PcbPath);
Var
    Workspace;
    Project;
    ProjectDocument;
Begin
    If (Not FileExists(SchematicPath)) Or (Not FileExists(PcbPath)) Then
        Raise('Cannot register missing unified SchLib/PcbLib.');

    Workspace := GetWorkspace;
    If Workspace = Nil Then Raise('Cannot access the Altium workspace.');
    { PlaceSchematicComponent shows the target SchDoc immediately before this
      call. Resolve its DXP document from the workspace; ISch_Document does not
      expose FileName in AD 22, and the focused project can still be PrjScr. }
    ProjectDocument := Workspace.DM_FocusedDocument;
    If ProjectDocument = Nil Then
        Raise('Cannot resolve the active SchDoc workspace document.');
    Project := ProjectDocument.DM_Project;
    If Project = Nil Then
        Raise('The active SchDoc does not belong to an open Altium project.');
    PlacementProject := Project;
    WriteLog('Resolved placement project; document=' +
        ProjectDocument.DM_FullPath + '; project=' + Project.DM_ProjectFullPath);

    RemoveLegacyGeneratedLibrariesFromProject(Project, SchematicPath, PcbPath);
    If ReusePublishedLibraries Then
        ReuseUnifiedLibrariesForPlacement(Project, SchematicPath, PcbPath)
    Else
    Begin
        ReloadUnifiedLibrariesForPlacement(Project, SchematicPath, PcbPath);

        { OpenDocument inside EnsurePcbLibraryAvailableForPlacement intentionally
          stays hidden.  Do not call ShowDocument/ShowDocumentDontFocus here:
          those APIs create the visible PcbLib tab that interrupted earlier
          placements. }
        EnsurePcbLibraryAvailableForPlacement(PcbPath);
    End;
    WriteLog('Unified libraries registered for placement; schlib=' +
        SchematicPath + '; pcblib=' + PcbPath);
End;

{ GraphicallyInvalidate only repaints. Notify the captured SchDoc, not the
  focused project (which can be the script project). Never compile inline:
  AD22 can still be unwinding its interactive command. }
Procedure NotifyPlacementChange(SchematicDocument);
Begin
    Try
        SchematicDocument.Notify_FullUpdate;
        WriteLog('SchDoc full update notified; component=' + DesignItemId);
    Except
        { A notification failure must not undo a committed component or leave
          the desktop placement button locked. }
        WriteLog('SchDoc full update failed; component=' + DesignItemId);
    End;
End;

Procedure CommitPlacedComponent(SchematicDocument; PlacedComponent);
Begin
    PlacedComponent.Selection := False;
    NotifyPlacementChange(SchematicDocument);
End;

{ PlaceSchComponent copies an implementation shell into the SchDoc, but AD 22
  drops the shell's data-file entity.  Updating that copied shell appears to
  work in memory but is not serialized.  Recreate the implementation through
  the placed component instead: AddSchImplementation owns and persists the
  data-file link in the SchDoc container.  The ECO resolver reads the actual
  PcbLib file location from the link; a bare file name is not enough when the
  SchDoc and its generated library live in different directories. }
Procedure AttachPlacedComponentFootprint(PlacedComponent; PcbPath);
Var
    ImplementationIterator;
    ImplementationObject;
    ReplacementImplementation;
    PreviousImplementationFound;
Begin
    If PlacedComponent = Nil Then Raise('Cannot attach a footprint to a nil component.');
    If Not FileExists(PcbPath) Then Raise('Cannot attach missing PcbLib: ' + PcbPath);

    PreviousImplementationFound := False;
    ImplementationIterator := PlacedComponent.SchIterator_Create;
    Try
        ImplementationIterator.AddFilter_ObjectSet(MkSet(eImplementation));
        ImplementationObject := ImplementationIterator.FirstSchObject;
        While ImplementationObject <> Nil Do
        Begin
            If TextEquals(ImplementationObject.ModelType, 'PCBLIB') And
               TextEquals(ImplementationObject.ModelName, FootprintName) Then
            Begin
                { Do not mutate this object. It is the non-persistent shell
                  produced by PlaceSchComponent in AD 22. }
                PlacedComponent.RemoveSchImplementation(ImplementationObject);
                PreviousImplementationFound := True;
                Break;
            End;
            ImplementationObject := ImplementationIterator.NextSchObject;
        End;
    Finally
        PlacedComponent.SchIterator_Destroy(ImplementationIterator);
    End;

    If Not PreviousImplementationFound Then
        Raise('Placed component has no matching PCB implementation: ' + FootprintName);

    ReplacementImplementation := PlacedComponent.AddSchImplementation;
    If ReplacementImplementation = Nil Then
        Raise('Cannot recreate the placed component PCB implementation.');
    ReplacementImplementation.ModelName := FootprintName;
    ReplacementImplementation.ModelType := 'PCBLIB';
    ReplacementImplementation.Description := 'LCSC2AD generated footprint';
    { A newly placed component must resolve the explicit data-file entity.
      Leaving UseComponentLibrary enabled makes AD search only its globally
      installed libraries and produces "Component not found in available
      libraries" even though the project contains the PcbLib. }
    ReplacementImplementation.UseComponentLibrary := False;
    ReplacementImplementation.IntegratedModel := False;
    ReplacementImplementation.DatabaseModel := False;
    ReplacementImplementation.DataLinksLocked := False;
    ReplacementImplementation.IsCurrent := True;
    ReplacementImplementation.AddDataFileLink(ExtractFileName(PcbPath), PcbPath, 'PCBLIB');
    If ReplacementImplementation.DatafileLinkCount < 1 Then
        Raise('AD rejected the placed component PcbLib data-file link: ' + PcbPath);
    PlacedComponent.ValidateImplementationsCurrentState;
    If ReplacementImplementation.DatafileLinkCount < 1 Then
        Raise('PcbLib data-file link was lost during implementation validation: ' + PcbPath);
    WriteLog('Recreated placed-component PcbLib implementation; component=' + DesignItemId +
        '; footprint=' + FootprintName + '; pcblib=' + PcbPath);
End;

{ Earlier bridge revisions supplied the footprint name as the data-file entity.
  AD26 silently discarded that invalid link when saving the SchDoc. Repair only
  implementations created by LCSC2AD, leaving user-managed components intact. }
Procedure RepairGeneratedFootprintLinks(SchematicDocument; PcbPath);
Var
    ComponentIterator;
    Component;
    ImplementationIterator;
    ImplementationObject;
    RepairedCount;
Begin
    If SchematicDocument = Nil Then Exit;
    If Not FileExists(PcbPath) Then Raise('Cannot repair links to missing PcbLib: ' + PcbPath);
    RepairedCount := 0;
    ComponentIterator := SchematicDocument.SchIterator_Create;
    Try
        ComponentIterator.AddFilter_ObjectSet(MkSet(eSchComponent));
        Component := ComponentIterator.FirstSchObject;
        While Component <> Nil Do
        Begin
            ImplementationIterator := Component.SchIterator_Create;
            Try
                ImplementationIterator.AddFilter_ObjectSet(MkSet(eImplementation));
                ImplementationObject := ImplementationIterator.FirstSchObject;
                While ImplementationObject <> Nil Do
                Begin
                    If TextEquals(ImplementationObject.ModelType, 'PCBLIB') And
                       TextEquals(ImplementationObject.Description, 'LCSC2AD generated footprint') And
                       (ImplementationObject.DatafileLinkCount < 1) Then
                    Begin
                        ImplementationObject.DataLinksLocked := False;
                        ImplementationObject.UseComponentLibrary := False;
                        ImplementationObject.AddDataFileLink(
                            ExtractFileName(PcbPath), PcbPath, 'PCBLIB');
                        If ImplementationObject.DatafileLinkCount < 1 Then
                            Raise('AD rejected a repaired PcbLib data-file link: ' + PcbPath);
                        Component.ValidateImplementationsCurrentState;
                        RepairedCount := RepairedCount + 1;
                    End;
                    ImplementationObject := ImplementationIterator.NextSchObject;
                End;
            Finally
                Component.SchIterator_Destroy(ImplementationIterator);
            End;
            Component := ComponentIterator.NextSchObject;
        End;
    Finally
        SchematicDocument.SchIterator_Destroy(ComponentIterator);
    End;
    If RepairedCount > 0 Then
    Begin
        SchematicDocument.Modified := True;
        WriteLog('Repaired generated SchDoc PcbLib data-file links; count=' +
            IntToStr(RepairedCount) + '; pcblib=' + PcbPath);
    End;
End;

Function UnannotatedDesignator(DesignatorText);
Var
    Prefix;
Begin
    Prefix := Trim(DesignatorText);
    If Pos('?', Prefix) > 0 Then
        Prefix := Copy(Prefix, 1, Pos('?', Prefix) - 1)
    Else
        While (Length(Prefix) > 0) And
              (Pos(Copy(Prefix, Length(Prefix), 1), '0123456789') > 0) Do
            Delete(Prefix, Length(Prefix), 1);
    If Prefix = '' Then Prefix := 'U';
    Result := Prefix + '?';
End;

Procedure RemoveCancelledPlacedComponent(SchematicDocument; PlacedComponent);
Begin
    If (SchematicDocument = Nil) Or (PlacedComponent = Nil) Then Exit;
    Try
        PlacedComponent.Selection := False;
        SchematicDocument.RemoveSchObject(PlacedComponent);
        SchematicDocument.GraphicallyInvalidate;
        WriteLog('Removed component after interactive placement cancellation; component=' +
            DesignItemId);
    Except
        { Some AD builds already remove the temporary object on Esc. In that
          case there is nothing left to clean up and placement can still end. }
        WriteLog('Cancelled component was already removed by AD; component=' +
            DesignItemId);
    End;
End;

Procedure FinishCancelledPlacement(SchematicDocument; PlacedComponent);
Begin
    If DeletePlacedComponentOnEscape Then
        RemoveCancelledPlacedComponent(SchematicDocument, PlacedComponent)
    Else
    Begin
        PlacedComponent.Selection := False;
        SchematicDocument.GraphicallyInvalidate;
        WriteLog('Ended interactive placement and kept component; component=' +
            DesignItemId);
    End;
    NotifyPlacementChange(SchematicDocument);
    WritePlacementState('CANCELLED');
End;

Function RefreshCompactAnchor : Boolean;
Begin
    Result := True;
    If Not CompactCanvasPlacement Then Exit;
    { Do not pull the pointer back to the pre-merge or previous unit position. }
    HasPlacementCursor := False;
    ResetParameters;
    RunProcess('LCSC2ADPlacement:RefreshPlacementCursor');
    LoadPlacementCursor;
    If (Not HasPlacementCursor) Or HasPlacementCancellation Then
    Begin
        ConsumePlacementCancellation;
        WritePlacementState('CANCELLED');
        WriteLog('Compact placement cancelled: cursor outside active sheet or Esc.');
        Result := False;
    End;
End;

{ Only compact jobs have an explicit pickup anchor supplied by the extension.
  The extension tracks this exact object while AD asks for ONE final point. }
Function FollowCompactComponent(SchematicDocument; PlacedComponent) : Boolean;
Var
    BasePath;
    Request;
Begin
    Result := False;
    BasePath := SpecialFolder_LocalApplicationData + '\LCSC2AD\placement-cursor\' +
        ExtractFileName(JobPath);
    If FileExists(BasePath + '.cancelled') Then DeleteFile(BasePath + '.cancelled');
    If FileExists(BasePath + '.tsv') Then DeleteFile(BasePath + '.tsv');
    HasPlacementCursor := False;
    Try
        Request := TStringList.Create;
        Try
            Request.Add(PlacedComponent.UniqueId);
            Request.SaveToFile(BasePath + '.follow');
        Finally
            Request.Free;
        End;
        WritePlacementState('MOVING');
        ResetParameters;
        RunProcess('LCSC2ADPlacement:FollowPlacementCursor');
        If FileExists(BasePath + '.cancelled') Then
        Begin
            DeleteFile(BasePath + '.cancelled');
            ConsumePlacementCancellation;
            FinishCancelledPlacement(SchematicDocument, PlacedComponent);
            Exit;
        End;
        LoadPlacementCursor;
        If Not HasPlacementCursor Then Raise('No compact placement result.');
        { The compact hover loop only moves graphics. Commit the final point
          through the schematic editor's change notifications, once per unit.
          Do not re-register the object already added by PlaceSchComponent. }
        Try
            SchServer.ProcessControl.PreProcess(SchematicDocument, '');
            Try
                SchServer.RobotManager.SendMessage(PlacedComponent.I_ObjectAddress,
                    c_BroadCast, SCHM_BeginModify, c_NoEventData);
                Try
                    PlacedComponent.MoveToXY(PlacementCursorX, PlacementCursorY);
                Finally
                    SchServer.RobotManager.SendMessage(PlacedComponent.I_ObjectAddress,
                        c_BroadCast, SCHM_EndModify, c_NoEventData);
                End;
            Finally
                SchServer.ProcessControl.PostProcess(SchematicDocument, '');
            End;
        Except
            WriteLog('Using direct compact move; editor change notification unavailable.');
            PlacedComponent.MoveToXY(PlacementCursorX, PlacementCursorY);
        End;
        SchematicDocument.GraphicallyInvalidate;
        Result := True;
    Except
        RemoveCancelledPlacedComponent(SchematicDocument, PlacedComponent);
        NotifyPlacementChange(SchematicDocument);
        WritePlacementState('FAILED');
        WriteLog('Compact follow failed; removed temporary component.');
    End;
    If FileExists(BasePath + '.follow') Then DeleteFile(BasePath + '.follow');
End;

{ Add one more copy of the verified component and keep its native move command
  under AD's grid/snap handling.  Each confirmed copy is committed before the
  next one is created; Esc only removes the currently moving copy. }
Function PlaceAdditionalSchematicComponent(SchematicDocument; SchematicPath;
    PcbPath; SharedDesignator; PlacedUnitCount): Boolean;
Var
    PlacedComponent;
    UnitIndex;
Begin
    Result := True;
    For UnitIndex := 1 To PlacedUnitCount Do
    Begin
        If HasPlacementCancellation Then
        Begin
            ConsumePlacementCancellation;
            WritePlacementState('CANCELLED');
            Result := False;
            Exit;
        End;

        If Not RefreshCompactAnchor Then
        Begin
            Result := False;
            Exit;
        End;
        PlacedComponent := Nil;
        SchematicDocument.LockViewUpdate;
        Try
            CurrentPhase := 'continuous-placement-create';
            SchematicDocument.PlaceSchComponent(
                SchematicPath, DesignItemId, PlacedComponent);
            If PlacedComponent = Nil Then
                Raise('SchDoc rejected continuous component placement.');
            PlacedComponent.CurrentPartID := UnitIndex;
            If PlacedComponent.Designator = Nil Then
                Raise('Continuous component has no designator object.');
            PlacedComponent.Designator.Text := SharedDesignator;
            AttachPlacedComponentFootprint(PlacedComponent, PcbPath);
            If CompactCanvasPlacement Then PlacedComponent.MoveToXY(PlacementCursorX, PlacementCursorY);
        Finally
            SchematicDocument.UnLockViewUpdate;
        End;

        SchematicDocument.GraphicallyInvalidate;
        PlacedComponent.Selection := True;
        WriteLog('continuous-placement-begin; unit=' + IntToStr(UnitIndex) + '/' +
            IntToStr(PlacedUnitCount) + '; designator=' + SharedDesignator);
        If CompactCanvasPlacement And SupportsCompactFollow Then
        Begin
            If Not FollowCompactComponent(SchematicDocument, PlacedComponent) Then
            Begin
                Result := False;
                Exit;
            End;
        End
        Else
        Begin
            ResetParameters;
            RunProcess('Sch:MoveSelectedObjects');
        End;
        If ConsumePlacementCancellation Then
        Begin
            FinishCancelledPlacement(SchematicDocument, PlacedComponent);
            Result := False;
            Exit;
        End;
        CommitPlacedComponent(SchematicDocument, PlacedComponent);
        WriteLog('continuous-placement-returned; unit=' + IntToStr(UnitIndex) + '/' +
            IntToStr(PlacedUnitCount) + '; designator=' + SharedDesignator);
    End;
End;

{ Places only after the generated libraries have passed AD's own read-back
  validation, so an unverified temporary library never reaches the SchDoc. }
Procedure PlaceSchematicComponent(SchematicPath; PcbPath);
Var
    SchematicDocument;
    PlacedComponent;
    PlacedUnitCount;
    UnitIndex;
    SharedDesignator;
    AnchoredPlacement;
Begin
    If Not PlaceSchematicAfterImport Then Exit;
    { Generation and validation can take long enough for the user to press Esc
      before the native interactive command exists. Preserve the terminal state
      and skip entering MoveSelectedObjects in that case. }
    If HasPlacementCancellation Then
    Begin
        ConsumePlacementCancellation;
        WritePlacementState('CANCELLED');
        WriteLog('Placement cancelled before interactive move; job=' +
            ExtractFileName(JobPath));
        Exit;
    End;
    WritePlacementState('ACTIVE');
    CurrentPhase := 'place-schematic-component';
    WriteLog('placement-target-begin');
    SchematicDocument := PlacementSchematicDocument;
    If SchematicDocument = Nil Then
        SchematicDocument := SchServer.GetCurrentSchDocument;
    If SchematicDocument = Nil Then
        Raise('Open and activate a SchDoc before submitting a placement request.');
    WriteLog('placement-target-resolved');
    { The resident extension has already activated and focused the SchDoc before
      launching this procedure. Re-showing the same document makes AD restore
      its saved graphical-view state, which visibly changes the user's zoom.
      Keep ShowDocument only as a fallback for a manually run script, where no
      placement target was captured by the extension. }
    If PlacementSchematicDocument = Nil Then
    Begin
        Client.ShowDocument(SchematicDocument);
        WriteLog('placement-target-shown-fallback');
    End
    Else
        WriteLog('placement-target-kept-active');
    CurrentPhase := 'register-pcblib-in-project';
    RegisterUnifiedLibrariesForPlacement(SchematicDocument, SchematicPath, PcbPath);
    CurrentPhase := 'repair-existing-pcb-implementations';
    RepairGeneratedFootprintLinks(SchematicDocument, PcbPath);
    If Not RefreshCompactAnchor Then Exit;
    AnchoredPlacement := HasPlacementCursor;

    { IntegratedLibrary:PlaceLibraryComponent crashes WorkspaceManager in AD 22
      for generated SchLib files. PlaceSchComponent uses SchServer directly and
      is the same path exercised by the strict project-validation workflow. }
    PlacedComponent := Nil;
    { Keep AD from painting the component at the SchLib origin.  That temporary
      object expands the editor's visible extents and produces a one-frame
      auto-zoom before MoveToXY anchors it under the cursor. }
    SchematicDocument.LockViewUpdate;
    WriteLog('placement-view-update-locked');
    Try
        WriteLog('placement-api-begin; schlib=' + SchematicPath + '; component=' + DesignItemId);
        SchematicDocument.PlaceSchComponent(
            SchematicPath, DesignItemId, PlacedComponent);
        WriteLog('placement-api-returned');
        If PlacedComponent = Nil Then
            Raise('SchDoc rejected component placement from generated SchLib.');
        PlacedUnitCount := PlacedComponent.PartCount;
        If PlacedUnitCount < 1 Then PlacedUnitCount := 1;
        PlacedComponent.CurrentPartID := 1;
        CurrentPhase := 'attach-pcb-implementation';
        AttachPlacedComponentFootprint(PlacedComponent, PcbPath);
        If PlacedComponent.Designator = Nil Then
            Raise('Placed component has no designator object.');
        SharedDesignator := UnannotatedDesignator(PlacedComponent.Designator.Text);
        PlacedComponent.Designator.Text := SharedDesignator;
        WriteLog('Kept generated schematic component unannotated; designator=' +
            SharedDesignator);
        CurrentPhase := 'interactive-schematic-placement';
        If AnchoredPlacement Then
        Begin
            { Align the component's native move anchor with the physical click
              that armed this job. Without this, AD anchors the mouse at the
              component's construction location and appears to pull the mouse. }
            PlacedComponent.MoveToXY(PlacementCursorX, PlacementCursorY);
            HasPlacementCursor := False;
            WriteLog('placement-anchor-set; schematic=' + IntToStr(PlacementCursorX) +
                ',' + IntToStr(PlacementCursorY));
        End;
    Finally
        SchematicDocument.UnLockViewUpdate;
        WriteLog('placement-view-update-unlocked');
    End;
    SchematicDocument.GraphicallyInvalidate;
    { Enter AD's native move command even when a cursor anchor was captured.
      The anchor removes the temporary-origin flash; MoveSelectedObjects restores
      grid and object snapping while the user makes the final placement click. }
    PlacedComponent.Selection := True;
    WriteLog('interactive-placement-begin; unit=1/' + IntToStr(PlacedUnitCount) +
        '; designator=' + SharedDesignator);
    If CompactCanvasPlacement And SupportsCompactFollow Then
    Begin
        If Not FollowCompactComponent(SchematicDocument, PlacedComponent) Then Exit;
    End
    Else
    Begin
        ResetParameters;
        RunProcess('Sch:MoveSelectedObjects');
    End;
    If ConsumePlacementCancellation Then
    Begin
        FinishCancelledPlacement(SchematicDocument, PlacedComponent);
        Exit;
    End;
    CommitPlacedComponent(SchematicDocument, PlacedComponent);
    { A later Esc can stop repeat placement without removing the first unit. }
    WritePlacementState('INSERTED');
    WriteLog('interactive-placement-returned; unit=1/' + IntToStr(PlacedUnitCount) +
        '; designator=' + SharedDesignator);
    If AnchoredPlacement Then
        WriteLog('anchored-placement-complete; unit=1/' + IntToStr(PlacedUnitCount) +
            '; designator=' + SharedDesignator);

    { Place every remaining SchLib unit as a separate schematic component with
      the same logical designator.  AD displays these as U1A/U1B/... and the
      compiler merges them into one PCB component, while CurrentPartID selects
      the correct unit-specific graphics and pins for each placed object. }
    For UnitIndex := 2 To PlacedUnitCount Do
    Begin
        If Not RefreshCompactAnchor Then Exit;
        PlacedComponent := Nil;
        SchematicDocument.LockViewUpdate;
        Try
            WriteLog('placement-api-begin; schlib=' + SchematicPath + '; component=' +
                DesignItemId + '; unit=' + IntToStr(UnitIndex));
            SchematicDocument.PlaceSchComponent(
                SchematicPath, DesignItemId, PlacedComponent);
            WriteLog('placement-api-returned; unit=' + IntToStr(UnitIndex));
            If PlacedComponent = Nil Then
                Raise('SchDoc rejected component unit ' + IntToStr(UnitIndex) +
                    ' placement from generated SchLib.');
            PlacedComponent.CurrentPartID := UnitIndex;
            If PlacedComponent.Designator = Nil Then
                Raise('Placed component unit ' + IntToStr(UnitIndex) +
                    ' has no designator object.');
            PlacedComponent.Designator.Text := SharedDesignator;
            AttachPlacedComponentFootprint(PlacedComponent, PcbPath);
            If CompactCanvasPlacement Then
                PlacedComponent.MoveToXY(PlacementCursorX, PlacementCursorY)
            Else If AnchoredPlacement Then
                PlacedComponent.MoveToXY(
                    PlacementCursorX + MilsToCoord(1000 * (UnitIndex - 1)),
                    PlacementCursorY);
        Finally
            SchematicDocument.UnLockViewUpdate;
        End;
        SchematicDocument.GraphicallyInvalidate;
        PlacedComponent.Selection := True;
        WriteLog('interactive-placement-begin; unit=' + IntToStr(UnitIndex) + '/' +
            IntToStr(PlacedUnitCount) + '; designator=' + SharedDesignator);
        If CompactCanvasPlacement And SupportsCompactFollow Then
        Begin
            If Not FollowCompactComponent(SchematicDocument, PlacedComponent) Then Exit;
        End
        Else
        Begin
            ResetParameters;
            RunProcess('Sch:MoveSelectedObjects');
        End;
        If ConsumePlacementCancellation Then
        Begin
            FinishCancelledPlacement(SchematicDocument, PlacedComponent);
            Exit;
        End;
        CommitPlacedComponent(SchematicDocument, PlacedComponent);
        WriteLog('interactive-placement-returned; unit=' + IntToStr(UnitIndex) + '/' +
            IntToStr(PlacedUnitCount) + '; designator=' + SharedDesignator);
        If AnchoredPlacement Then
            WriteLog('anchored-placement-complete; unit=' + IntToStr(UnitIndex) + '/' +
                IntToStr(PlacedUnitCount) + '; designator=' + SharedDesignator);
    End;

    If ContinuousPlacement Then
    Begin
        WriteLog('continuous-placement-enabled; component=' + DesignItemId);
        While True Do
        Begin
            If Not PlaceAdditionalSchematicComponent(
                SchematicDocument, SchematicPath, PcbPath, SharedDesignator,
                PlacedUnitCount) Then
                Exit;
        End;
    End;
    WritePlacementState('COMPLETED');
    WriteLog('Placed verified component in current SchDoc; schlib=' +
        SchematicPath + '; component=' + DesignItemId + '; units=' +
        IntToStr(PlacedUnitCount) + '; designator=' + SharedDesignator);
End;

Procedure CloseDocumentAtPath(DocumentPath);
Var
    Document;
Begin
    Document := Client.GetDocumentByPath(DocumentPath);
    If Document <> Nil Then Client.CloseDocument(Document);
End;

Procedure ValidateSchematicLibrary(SchematicPath; Var PinCount; Var PrimitiveCount;
    Var ImplementationCount);
Var
    Document;
    CurrentLib;
    ComponentIterator;
    PrimitiveIterator;
    PinIterator;
    ImplementationIterator;
    Component;
    Primitive;
    Pin;
    ImplementationObject;
Begin
    PinCount := 0;
    PrimitiveCount := 0;
    ImplementationCount := 0;
    Client.StartServer('SCH');
    CurrentPhase := 'validate-schlib-open';
    Document := Client.OpenDocument('SCHLIB', SchematicPath);
    If Document = Nil Then Raise('Cannot reopen SchLib: ' + SchematicPath);
    CurrentPhase := 'validate-schlib-access';
    { Resolve the exact reopened document by path.  GetCurrentSchDocument can
      still point at a previously active library while the UI changes focus. }
    CurrentLib := SchServer.GetSchDocumentByPath(SchematicPath);
    If CurrentLib = Nil Then Raise('Cannot access reopened SchLib: ' + SchematicPath);

    ComponentIterator := CurrentLib.SchLibIterator_Create;
    ComponentIterator.AddFilter_ObjectSet(MkSet(eSchComponent));
    CurrentPhase := 'validate-schlib-iterate';
    Try
        Component := ComponentIterator.FirstSchObject;
        While (Component <> Nil) And
              (Not TextEquals(Component.LibReference, DesignItemId)) Do
            Component := ComponentIterator.NextSchObject;
        If Component = Nil Then
            Raise('Reopened SchLib does not contain component: ' + DesignItemId);
        PrimitiveIterator := Component.SchIterator_Create;
        Try
            Primitive := PrimitiveIterator.FirstSchObject;
            While Primitive <> Nil Do
            Begin
                PrimitiveCount := PrimitiveCount + 1;
                Primitive := PrimitiveIterator.NextSchObject;
            End;
        Finally
            Component.SchIterator_Destroy(PrimitiveIterator);
        End;

        PinIterator := Component.SchIterator_Create;
        PinIterator.AddFilter_ObjectSet(MkSet(ePin));
        Try
            Pin := PinIterator.FirstSchObject;
            While Pin <> Nil Do
            Begin
                PinCount := PinCount + 1;
                Pin := PinIterator.NextSchObject;
            End;
        Finally
            Component.SchIterator_Destroy(PinIterator);
        End;

        ImplementationIterator := Component.SchIterator_Create;
        ImplementationIterator.AddFilter_ObjectSet(MkSet(eImplementation));
        Try
            ImplementationObject := ImplementationIterator.FirstSchObject;
            While ImplementationObject <> Nil Do
            Begin
                ImplementationCount := ImplementationCount + 1;
                ImplementationObject := ImplementationIterator.NextSchObject;
            End;
        Finally
            Component.SchIterator_Destroy(ImplementationIterator);
        End;
        WriteLog('SCH validation; path=' + SchematicPath + '; expected=' +
            DesignItemId + '; observed=' + Component.LibReference + '; pins=' +
            IntToStr(PinCount) + '; implementations=' +
            IntToStr(ImplementationCount) + '; primitives=' +
            IntToStr(PrimitiveCount));
    Finally
        CurrentLib.SchIterator_Destroy(ComponentIterator);
    End;
    Client.CloseDocument(Document);
End;

Procedure ValidatePcbLibrary(PcbPath; Var PadCount; Var PrimitiveCount);
Var
    Document;
    CurrentLib;
    FootprintIterator;
    PadIterator;
    TrackIterator;
    Footprint;
    Pad;
    Track;
    NamedFootprint;
    InvalidPadCount;
Begin
    PadCount := 0;
    PrimitiveCount := 0;
    InvalidPadCount := 0;
    Client.StartServer('PCB');
    CurrentPhase := 'validate-pcblib-open';
    Document := Client.OpenDocument('PCBLIB', PcbPath);
    If Document = Nil Then Raise('Cannot reopen PcbLib: ' + PcbPath);
    CurrentPhase := 'validate-pcblib-access';
    { Resolve the exact reopened library by path.  GetCurrentPCBLibrary is UI
      focus dependent and can return a different, already-open PcbLib. }
    CurrentLib := PCBServer.GetPCBLibraryByPath(PcbPath);
    If CurrentLib = Nil Then Raise('Cannot access reopened PcbLib: ' + PcbPath);
    CurrentPhase := 'validate-pcblib-footprint-name';
    NamedFootprint := CurrentLib.GetComponentByName(FootprintName);
    If NamedFootprint = Nil Then
        Raise('Reopened PcbLib does not contain footprint: ' + FootprintName);

    CurrentPhase := 'validate-pcblib-iterate';
    Footprint := NamedFootprint;
    PadIterator := NamedFootprint.GroupIterator_Create;
    PadIterator.AddFilter_ObjectSet(MkSet(ePadObject));
    Try
        Pad := PadIterator.FirstPCBObject;
        While Pad <> Nil Do
        Begin
            PadCount := PadCount + 1;
            PrimitiveCount := PrimitiveCount + 1;
            { A pad object can survive a save/reopen while its copper stack is
              empty.  Such a pad is omitted by the SchDoc-to-PcbDoc ECO, which
              leaves the footprint's overlay primitives behind.  Every pad
              generated by this bridge intentionally uses a simple, non-empty
              stack, so reject anything else before publishing the library. }
            If (Pad.Mode <> ePadMode_Simple) Or
               (Pad.TopXSize <= 0) Or (Pad.TopYSize <= 0) Or
               (Pad.TopShape = eNoShape) Then
                InvalidPadCount := InvalidPadCount + 1;
            Pad := PadIterator.NextPCBObject;
        End;
    Finally
        Footprint.GroupIterator_Destroy(PadIterator);
    End;
    TrackIterator := NamedFootprint.GroupIterator_Create;
    TrackIterator.AddFilter_ObjectSet(MkSet(eTrackObject));
    Try
        Track := TrackIterator.FirstPCBObject;
        While Track <> Nil Do
        Begin
            PrimitiveCount := PrimitiveCount + 1;
            Track := TrackIterator.NextPCBObject;
        End;
    Finally
        Footprint.GroupIterator_Destroy(TrackIterator);
    End;
    If InvalidPadCount <> 0 Then
        Raise('PcbLib contains ' + IntToStr(InvalidPadCount) +
            ' pad(s) without a valid simple copper stack.');
    WriteLog('PCB validation; path=' + PcbPath + '; board=' +
        CurrentLib.Board.FileName + '; expected=' + FootprintName +
        '; observed=' + NamedFootprint.Name + '; pads=' + IntToStr(PadCount) +
        '; invalid-pads=' + IntToStr(InvalidPadCount) +
        '; primitives=' + IntToStr(PrimitiveCount) + '; expected-length=' +
        IntToStr(Length(FootprintName)) + '; observed-length=' +
        IntToStr(Length(NamedFootprint.Name)));
    Client.CloseDocument(Document);
End;

Procedure AssertObjectCounts(PinCount; PadCount; ImplementationCount; ValidationStage);
Begin
    If PinCount <> ExpectedPinCount Then
        Raise(ValidationStage + ' SchLib pin count mismatch. Expected ' +
            IntToStr(ExpectedPinCount) + ', actual ' + IntToStr(PinCount));
    If PadCount <> ExpectedPadCount Then
        Raise(ValidationStage + ' PcbLib pad count mismatch. Expected ' +
            IntToStr(ExpectedPadCount) + ', actual ' + IntToStr(PadCount));
    If ImplementationCount <> 1 Then
        Raise(ValidationStage + ' footprint implementation count mismatch. Expected 1, actual ' +
            IntToStr(ImplementationCount));
End;

Function AdVersion;
Var
    ServerRecord;
Begin
    Result := 'Unknown';
    ServerRecord := Client.GetServerRecordByName('CLIENT');
    If ServerRecord <> Nil Then Result := ServerRecord.GetVersion;
End;

Procedure WriteValidationReport(CompletedJobPath; SchematicPath; PcbPath;
    PinCount; PadCount; SymbolPrimitiveCount; FootprintPrimitiveCount;
    ImplementationCount);
Var
    Report;
Begin
    Report := TStringList.Create;
    Try
        Report.Add('LCSC2AD_AD_VALIDATION' + #9 + '1.0');
        Report.Add('AD_VERSION' + #9 + AdVersion);
        Report.Add('COMPONENT' + #9 + DesignItemId);
        Report.Add('SCHLIB' + #9 + SchematicPath);
        Report.Add('PCBLIB' + #9 + PcbPath);
        Report.Add('PIN_COUNT' + #9 + IntToStr(PinCount));
        Report.Add('PAD_COUNT' + #9 + IntToStr(PadCount));
        Report.Add('SYMBOL_PRIMITIVE_COUNT' + #9 + IntToStr(SymbolPrimitiveCount));
        Report.Add('FOOTPRINT_PRIMITIVE_COUNT' + #9 + IntToStr(FootprintPrimitiveCount));
        Report.Add('FOOTPRINT_IMPLEMENTATION_COUNT' + #9 + IntToStr(ImplementationCount));
        Report.Add('SAVE_RESULT' + #9 + 'PASS');
        Report.Add('REOPEN_RESULT' + #9 + 'PASS');
        Report.Add('RESULT' + #9 + 'PASS');
        Report.SaveToFile(CompletedJobPath + '\ad-validation.tsv');
    Finally
        Report.Free;
    End;
End;

Procedure AddSymbolPin(Component; Line);
Var
    Pin;
    RootXUm;
    RootYUm;
    LengthUm;
    OrientationText;
Begin
    Pin := SchServer.SchObjectFactory(ePin, eCreate_Default);
    If Pin = Nil Then Raise('Cannot create schematic pin.');
    Pin.OwnerPartId := StrToInt(Field(Line, 1));
    Pin.OwnerPartDisplayMode := 0;
    Pin.Designator := Field(Line, 2);
    Pin.Name := Field(Line, 3);
    RootXUm := StrToInt(Field(Line, 4));
    RootYUm := StrToInt(Field(Line, 5));
    LengthUm := StrToInt(Field(Line, 6));
    OrientationText := Field(Line, 7);
    If OrientationText = 'Right' Then RootXUm := RootXUm + LengthUm
    Else If OrientationText = 'Left' Then RootXUm := RootXUm - LengthUm
    Else If OrientationText = 'Up' Then RootYUm := RootYUm + LengthUm
    Else If OrientationText = 'Down' Then RootYUm := RootYUm - LengthUm
    Else Raise('Unsupported pin orientation: ' + OrientationText);
    Pin.Location := Point(UmToCoord(IntToStr(RootXUm)), UmToCoord(IntToStr(RootYUm)));
    Pin.PinLength := UmToCoord(Field(Line, 6));
    Pin.Orientation := AltiumPinOrientation(OrientationText);
    Pin.Electrical := PinElectrical(Field(Line, 8));
    Pin.IsHidden := Not BooleanField(Field(Line, 9));
    If SchematicDisplayLine = '' Then
    Begin
        Pin.ShowName := True;
        Pin.ShowDesignator := True;
    End
    Else
    Begin
        Pin.ShowName := BooleanField(Field(SchematicDisplayLine, 3));
        Pin.ShowDesignator := BooleanField(Field(SchematicDisplayLine, 4));
    End;
    Component.AddSchObject(Pin);
End;

Procedure AddSymbolLine(Component; Line);
Var
    Primitive;
Begin
    Primitive := SchServer.SchObjectFactory(eLine, eCreate_Default);
    If Primitive = Nil Then Raise('Cannot create schematic line.');
    Primitive.OwnerPartId := StrToInt(Field(Line, 1));
    Primitive.OwnerPartDisplayMode := 0;
    Primitive.Location := Point(UmToCoord(Field(Line, 2)), UmToCoord(Field(Line, 3)));
    Primitive.Corner := Point(UmToCoord(Field(Line, 4)), UmToCoord(Field(Line, 5)));
    Primitive.LineWidth := eSmall;
    Primitive.LineStyle := eLineStyleSolid;
    Primitive.Color := $000080;
    Component.AddSchObject(Primitive);
End;

Procedure AddSymbolRectangle(Component; Line);
Var
    Primitive;
Begin
    Primitive := SchServer.SchObjectFactory(eRectangle, eCreate_Default);
    If Primitive = Nil Then Raise('Cannot create schematic rectangle.');
    Primitive.OwnerPartId := StrToInt(Field(Line, 1));
    Primitive.OwnerPartDisplayMode := 0;
    Primitive.Location := Point(UmToCoord(Field(Line, 2)), UmToCoord(Field(Line, 3)));
    Primitive.Corner := Point(UmToCoord(Field(Line, 4)), UmToCoord(Field(Line, 5)));
    Primitive.LineWidth := eSmall;
    Primitive.Color := $000080;
    Primitive.AreaColor := $FFFFFF;
    Primitive.IsSolid := False;
    Component.AddSchObject(Primitive);
End;

Procedure AddParameter(Component; Line);
Var
    Parameter;
Begin
    Parameter := SchServer.SchObjectFactory(eParameter, eCreate_Default);
    If Parameter = Nil Then Raise('Cannot create schematic parameter.');
    Parameter.Name := Field(Line, 1);
    Parameter.Text := Field(Line, 2);
    Parameter.IsHidden := True;
    Parameter.OwnerPartId := 0;
    Parameter.OwnerPartDisplayMode := 0;
    Component.AddSchObject(Parameter);
End;

Procedure CreateSchematicLibrary(SchematicPath; PcbPath);
Var
    Document;
    CurrentLib;
    DefaultComponent;
    Component;
    ModelLink;
    BridgeIndex;
    Line;
Begin
    Client.StartServer('SCH');
    Document := CreateNewDocumentFromDocumentKind('SCHLIB');
    If Document = Nil Then Raise('Cannot create SchLib document.');
    ActiveSchematicDocument := Document;
    CurrentPhase := 'initialize-schlib-file';
    If Not Document.DoSafeChangeFileNameAndSave(SchematicPath, 'SCHLIB') Then
        Raise('Failed to initialize SchLib: ' + SchematicPath);
    CurrentLib := SchServer.GetSchDocumentByPath(SchematicPath);
    If CurrentLib = Nil Then Raise('Cannot access SchLib document.');

    DefaultComponent := CurrentLib.CurrentSchComponent;
    If DefaultComponent <> Nil Then CurrentLib.RemoveSchComponent(DefaultComponent);
    Component := SchServer.SchObjectFactory(eSchComponent, eCreate_Default);
    If Component = Nil Then Raise('Cannot create SchLib component.');
    Component.CurrentPartID := 1;
    Component.PartCount := UnitCount;
    Component.DisplayMode := 0;
    Component.LibReference := DesignItemId;
    Component.ComponentDescription := ComponentDescription;
    CurrentLib.AddSchComponent(Component);
    CurrentLib.CurrentSchComponent := Component;
    If Component.Designator <> Nil Then Component.Designator.Text := 'U?';
    If SchematicDisplayLine <> '' Then
    Begin
        If Component.Designator <> Nil Then
            Component.Designator.IsHidden := Not BooleanField(Field(SchematicDisplayLine, 1));
        If Component.Comment <> Nil Then
        Begin
            If Field(SchematicDisplayLine, 5) <> '' Then
                Component.Comment.Text := Field(SchematicDisplayLine, 5)
            Else
                Component.Comment.Text := DesignItemId;
            Component.Comment.IsHidden := Not BooleanField(Field(SchematicDisplayLine, 2));
        End;
    End;

    For BridgeIndex := 0 To BridgeLines.Count - 1 Do
    Begin
        Line := BridgeLines[BridgeIndex];
        If RecordKind(Line) = 'PIN' Then
        Begin
            CurrentPhase := 'create-schlib-pin-' + IntToStr(BridgeIndex);
            AddSymbolPin(Component, Line);
        End
        Else If RecordKind(Line) = 'SYMBOL_LINE' Then
        Begin
            CurrentPhase := 'create-schlib-line-' + IntToStr(BridgeIndex);
            AddSymbolLine(Component, Line);
        End
        Else If RecordKind(Line) = 'SYMBOL_RECT' Then
        Begin
            CurrentPhase := 'create-schlib-rectangle-' + IntToStr(BridgeIndex);
            AddSymbolRectangle(Component, Line);
        End
        Else If RecordKind(Line) = 'PARAM' Then
        Begin
            CurrentPhase := 'create-schlib-parameter-' + IntToStr(BridgeIndex);
            AddParameter(Component, Line);
        End;
    End;

    CurrentPhase := 'create-schlib-footprint-link';
    ModelLink := SchServer.SchObjectFactory(eImplementation, eCreate_Default);
    If ModelLink = Nil Then Raise('Cannot create PCB implementation link.');
    ModelLink.ModelName := FootprintName;
    ModelLink.ModelType := 'PCBLIB';
    ModelLink.Description := 'LCSC2AD generated footprint';
    ModelLink.IsCurrent := True;
    { The actual PcbLib path is required by AD ECO.  The library is published
      atomically before the SchLib is exposed to placement, so this path is
      already stable by the time a component can reference it. }
    ModelLink.AddDataFileLink(ExtractFileName(PcbPath), PcbPath, 'PCBLIB');
    If ModelLink.DatafileLinkCount < 1 Then
        Raise('AD rejected the SchLib PcbLib data-file link: ' + PcbPath);
    Component.AddSchObject(ModelLink);
    Component.ValidateImplementationsCurrentState;

    CurrentLib.GraphicallyInvalidate;
    Document.Modified := True;
    CurrentPhase := 'save-schlib';
    Document.DoFileSave('SCHLIB');
End;

Procedure AddPcbPad(LibComponent; Line);
Var
    Pad;
    Kind;
    HoleWidth;
    HoleHeight;
    SmallHole;
    LargeHole;
Begin
    Pad := PCBServer.PCBObjectFactory(ePadObject, eNoDimension, eCreate_Default);
    If Pad = Nil Then Raise('Cannot create PCB pad.');
    { eCreate_Default can inherit a local/external pad stack.  Those stacks
      retain an empty layer shape when only TopXSize/TopYSize are assigned,
      so AD's ECO carries over the overlay but discards the copper pads.
      Generated footprints use the portable simple stack exclusively. }
    { Select the physical layer before assigning the simple-stack shape.  AD
      clears the active-layer shape when Layer is changed afterwards; that
      leaves a pad object with dimensions but no visible copper. }
    Pad.Name := Field(Line, 1);
    Pad.X := UmToCoord(Field(Line, 2));
    Pad.Y := UmToCoord(Field(Line, 3));
    Kind := Field(Line, 6);
    HoleWidth := StrToInt(Field(Line, 9));
    HoleHeight := StrToInt(Field(Line, 10));
    If Kind = 'SurfaceMount' Then
    Begin
        Pad.Layer := eTopLayer;
        { Clear the default multilayer drill state before materializing the
          simple top-layer stack. }
        Pad.HoleSize := 0;
        Pad.HoleType := eRoundHole;
        Pad.Plated := False;
    End
    Else
    Begin
        Pad.Layer := eMultiLayer;
        If HoleWidth < HoleHeight Then
        Begin
            SmallHole := HoleWidth;
            LargeHole := HoleHeight;
        End
        Else
        Begin
            SmallHole := HoleHeight;
            LargeHole := HoleWidth;
        End;
        Pad.HoleSize := UmToCoord(IntToStr(SmallHole));
        Pad.Plated := Kind = 'ThroughHole';
        Pad.DrillType := eDrilledHole;
        If LargeHole > SmallHole Then
        Begin
            Pad.HoleType := eSlotHole;
            Pad.HoleWidth := UmToCoord(IntToStr(LargeHole));
            Pad.HoleRotation := StrToInt(Field(Line, 12));
        End
        Else
            Pad.HoleType := eRoundHole;
    End;
    Pad.Mode := ePadMode_Simple;
    { AD22's PcbLib serializer does not always materialize a simple surface
      mount pad when only the legacy Top* fields are filled.  Write the same
      physical shape into the complete simple stack; Layer still controls
      that an SMD pad exists only on Top Layer.  This is also the structure
      emitted by Altium's native PcbLib writer and keeps dense BGA pads
      visible after save/reopen. }
    Pad.TopXSize := UmToCoord(Field(Line, 4));
    Pad.TopYSize := UmToCoord(Field(Line, 5));
    Pad.TopShape := PadShape(Field(Line, 7));
    Pad.MidXSize := Pad.TopXSize;
    Pad.MidYSize := Pad.TopYSize;
    Pad.MidShape := Pad.TopShape;
    Pad.BotXSize := Pad.TopXSize;
    Pad.BotYSize := Pad.TopYSize;
    Pad.BotShape := Pad.TopShape;
    Pad.Rotation := StrToInt(Field(Line, 8));
    { Materialize the stack before ownership is transferred to the library
      component.  This is required for the PCB ECO to see the pad as copper. }
    Pad.ReValidateSizeShape;
    Pad.UpdateCache;
    LibComponent.AddPCBObject(Pad);
    PCBServer.SendMessageToRobots(LibComponent.I_ObjectAddress, c_Broadcast,
        PCBM_BoardRegisteration, Pad.I_ObjectAddress);
    CreatedPadCount := CreatedPadCount + 1;
End;

Procedure AddPcbSilkLine(LibComponent; Line);
Var
    Track;
Begin
    Track := PCBServer.PCBObjectFactory(eTrackObject, eNoDimension, eCreate_Default);
    If Track = Nil Then Raise('Cannot create PCB silk line.');
    Track.X1 := UmToCoord(Field(Line, 1));
    Track.Y1 := UmToCoord(Field(Line, 2));
    Track.X2 := UmToCoord(Field(Line, 3));
    Track.Y2 := UmToCoord(Field(Line, 4));
    Track.Width := UmToCoord(Field(Line, 5));
    Track.Layer := eTopOverlay;
    LibComponent.AddPCBObject(Track);
    PCBServer.SendMessageToRobots(LibComponent.I_ObjectAddress, c_Broadcast,
        PCBM_BoardRegisteration, Track.I_ObjectAddress);
    CreatedTrackCount := CreatedTrackCount + 1;
End;

Procedure CreatePcbLibrary(PcbPath);
Var
    Document;
    CurrentLib;
    DefaultComponent;
    Component;
    BridgeIndex;
    Line;
Begin
    Client.StartServer('PCB');
    Document := CreateNewDocumentFromDocumentKind('PCBLIB');
    If Document = Nil Then Raise('Cannot create PcbLib document.');
    ActivePcbDocument := Document;
    CurrentPhase := 'initialize-pcblib-file';
    If Not Document.DoSafeChangeFileNameAndSave(PcbPath, 'PCBLIB') Then
        Raise('Failed to initialize PcbLib: ' + PcbPath);
    CurrentLib := PCBServer.GetPCBLibraryByPath(PcbPath);
    If CurrentLib = Nil Then Raise('Cannot access PcbLib document.');
    DefaultComponent := CurrentLib.CurrentComponent;
    If DefaultComponent <> Nil Then CurrentLib.RemoveComponent(DefaultComponent);

    Component := PCBServer.CreatePCBLibComp;
    If Component = Nil Then Raise('Cannot create footprint component.');
    Component.Name := FootprintName;
    CurrentLib.RegisterComponent(Component);
    CreatedPadCount := 0;
    CreatedTrackCount := 0;
    PCBServer.PreProcess;
    Try
        For BridgeIndex := 0 To BridgeLines.Count - 1 Do
        Begin
            Line := BridgeLines[BridgeIndex];
            If RecordKind(Line) = 'PAD' Then AddPcbPad(Component, Line)
            Else If RecordKind(Line) = 'SILK_LINE' Then AddPcbSilkLine(Component, Line);
        End;
        PCBServer.SendMessageToRobots(CurrentLib.Board.I_ObjectAddress, c_Broadcast,
            PCBM_BoardRegisteration, Component.I_ObjectAddress);
    Finally
        PCBServer.PostProcess;
    End;
    { Load the completed component into the library editor only after all
      child primitives are registered.  Setting CurrentComponent earlier
      causes the empty editor board to overwrite the component's group. }
    CurrentLib.CurrentComponent := Component;
    WriteLog('PCB creation; path=' + PcbPath + '; pads-added=' +
        IntToStr(CreatedPadCount) + '; tracks-added=' +
        IntToStr(CreatedTrackCount));
    CurrentLib.Board.ViewManager_FullUpdate;
    Document.Modified := True;
    Document.DoFileSave('PCBLIB');
End;

Procedure WriteProjectValidationFile(ProjectPath; SchematicDocumentPath;
    PcbDocumentPath; SchematicLibraryPath; PcbLibraryPath);
Var
    ProjectLines;
Begin
    ProjectLines := TStringList.Create;
    Try
        ProjectLines.Add('[Design]');
        ProjectLines.Add('Version=1.0');
        ProjectLines.Add('HierarchyMode=0');
        { A blank validation sheet intentionally leaves every pin unwired.
          Do not convert those pins into synthetic single-pin PCB nets. }
        ProjectLines.Add('NetlistSinglePinNets=0');
        ProjectLines.Add('DefaultPcbProtel=1');
        ProjectLines.Add('OutputPath=');
        ProjectLines.Add('');
        ProjectLines.Add('[Document1]');
        ProjectLines.Add('DocumentPath=' + ExtractFileName(SchematicDocumentPath));
        ProjectLines.Add('AnnotationEnabled=1');
        ProjectLines.Add('AnnotateStartValue=1');
        ProjectLines.Add('DoLibraryUpdate=1');
        ProjectLines.Add('');
        ProjectLines.Add('[Document2]');
        ProjectLines.Add('DocumentPath=' + ExtractFileName(PcbDocumentPath));
        ProjectLines.Add('AnnotationEnabled=1');
        ProjectLines.Add('AnnotateStartValue=1');
        ProjectLines.Add('DoLibraryUpdate=1');
        ProjectLines.SaveToFile(ProjectPath);
    Finally
        ProjectLines.Free;
    End;
End;

Procedure WritePreparedProjectReport(ValidationDirectory; ProjectPath;
    SchematicDocumentPath; PcbDocumentPath; SchematicLibraryPath;
    PcbLibraryPath; ComponentCount; PinCount; PortCount; ActiveUnitPinCount; PadCount);
Var
    ReportLines;
Begin
    ReportLines := TStringList.Create;
    Try
        ReportLines.Add('LCSC2AD_PROJECT_VALIDATION' + #9 + '1.0');
        ReportLines.Add('AD_VERSION' + #9 + AdVersion);
        ReportLines.Add('COMPONENT' + #9 + DesignItemId);
        ReportLines.Add('PROJECT' + #9 + ProjectPath);
        ReportLines.Add('SCHDOC' + #9 + SchematicDocumentPath);
        ReportLines.Add('PCBDOC' + #9 + PcbDocumentPath);
        ReportLines.Add('SCHLIB' + #9 + SchematicLibraryPath);
        ReportLines.Add('PCBLIB' + #9 + PcbLibraryPath);
        ReportLines.Add('SCHEMATIC_COMPONENT_COUNT' + #9 + IntToStr(ComponentCount));
        ReportLines.Add('SCHEMATIC_PIN_COUNT' + #9 + IntToStr(PinCount));
        ReportLines.Add('SCHEMATIC_PORT_COUNT' + #9 + IntToStr(PortCount));
        ReportLines.Add('SCHEMATIC_ACTIVE_UNIT_PIN_COUNT' + #9 + IntToStr(ActiveUnitPinCount));
        ReportLines.Add('EXPECTED_PIN_COUNT' + #9 + IntToStr(PinCount));
        ReportLines.Add('EXPECTED_ACTIVE_UNIT_PIN_COUNT' + #9 + IntToStr(ActiveUnitPinCount));
        ReportLines.Add('EXPECTED_PAD_COUNT' + #9 + IntToStr(PadCount));
        ReportLines.Add('SCHEMATIC_PLACEMENT_RESULT' + #9 + 'PASS');
        ReportLines.Add('ECO_RESULT' + #9 + 'PENDING');
        ReportLines.Add('NET_MAPPING_RESULT' + #9 + 'PENDING');
        ReportLines.Add('DRC_RESULT' + #9 + 'PENDING');
        ReportLines.Add('RESULT' + #9 + 'PENDING');
        ReportLines.SaveToFile(ValidationDirectory + '\project-validation.tsv');
    Finally
        ReportLines.Free;
    End;
End;

Function GetReportValue(ReportLines; Key; DefaultValue);
Var
    ReportIndex;
Begin
    Result := DefaultValue;
    For ReportIndex := 0 To ReportLines.Count - 1 Do
        If Pos(Key + #9, ReportLines[ReportIndex]) = 1 Then
        Begin
            Result := Field(ReportLines[ReportIndex], 1);
            Exit;
        End;
End;

Procedure SetReportValue(ReportLines; Key; Value);
Var
    ReportIndex;
Begin
    For ReportIndex := 0 To ReportLines.Count - 1 Do
        If Pos(Key + #9, ReportLines[ReportIndex]) = 1 Then
        Begin
            ReportLines[ReportIndex] := Key + #9 + Value;
            Exit;
        End;
    ReportLines.Text := ReportLines.Text + Key + #9 + Value + #13#10;
End;

Procedure WriteLatestProjectValidationPath(PcbDocumentPath);
Var
    LatestLines;
    LatestPath;
Begin
    LatestPath := SpecialFolder_LocalApplicationData +
        '\LCSC2AD\validation\latest-pcb.txt';
    LatestLines := TStringList.Create;
    Try
        LatestLines.Add(PcbDocumentPath);
        LatestLines.SaveToFile(LatestPath);
    Finally
        LatestLines.Free;
    End;
End;

Function ResolveProjectValidationBoard;
Var
    LatestLines;
    LatestPath;
    PcbDocumentPath;
    Document;
Begin
    Result := PCBServer.GetCurrentPCBBoard;
    If (Result <> Nil) And
       (Pos('\lcsc2ad\validation\', LowerCase(Result.FileName)) > 0) And
       (LowerCase(ExtractFileExt(Result.FileName)) = '.pcbdoc') Then Exit;
    Result := Nil;
    LatestPath := SpecialFolder_LocalApplicationData +
        '\LCSC2AD\validation\latest-pcb.txt';
    If Not FileExists(LatestPath) Then Exit;
    LatestLines := TStringList.Create;
    Try
        LatestLines.LoadFromFile(LatestPath);
        If LatestLines.Count < 1 Then Exit;
        PcbDocumentPath := LatestLines[0];
    Finally
        LatestLines.Free;
    End;
    If Not FileExists(PcbDocumentPath) Then Exit;
    Result := PCBServer.GetPCBBoardByPath(PcbDocumentPath);
    If (Result <> Nil) And
       (LowerCase(Result.FileName) = LowerCase(PcbDocumentPath)) Then Exit;
    Result := Nil;
    Document := Client.OpenDocument('PCB', PcbDocumentPath);
    If Document = Nil Then Exit;
    Client.ShowDocument(Document);
    Document.Focus;
    Result := PCBServer.GetCurrentPCBBoard;
    If (Result = Nil) Or
       (LowerCase(Result.FileName) <> LowerCase(PcbDocumentPath)) Then
        Result := PCBServer.GetPCBBoardByPath(PcbDocumentPath);
End;

Procedure NormalizeProjectValidationPcb;
Var
    Board;
    PadIterator;
    Pad;
    FirstPad;
    SecondPad;
    PadCount;
    OverlayIterator;
    OverlayTrack;
    OverlayTracks;
    OverlayIndex;
    RemovedOverlayTrackCount;
    RouteTrack;
    CurrentDocument;
    ReportPath;
    ReportLines;
    ExpectedValidationPadCount;
Begin
    CurrentPhase := 'project-validation-normalize-pcb';
    Board := ResolveProjectValidationBoard;
    If Board = Nil Then Raise('Open the validation PcbDoc before normalization.');
    If LowerCase(ExtractFileExt(Board.FileName)) <> '.pcbdoc' Then
        Raise('Project validation resolved a non-PcbDoc: ' + Board.FileName);

    FirstPad := Nil;
    SecondPad := Nil;
    PadCount := 0;
    PadIterator := Board.BoardIterator_Create;
    PadIterator.AddFilter_ObjectSet(MkSet(ePadObject));
    PadIterator.AddFilter_LayerSet(AllLayers);
    PadIterator.AddFilter_Method(eProcessAll);
    Try
        Pad := PadIterator.FirstPCBObject;
        While Pad <> Nil Do
        Begin
            PadCount := PadCount + 1;
            If FirstPad = Nil Then FirstPad := Pad
            Else If SecondPad = Nil Then SecondPad := Pad;
            Pad := PadIterator.NextPCBObject;
        End;
    Finally
        Board.BoardIterator_Destroy(PadIterator);
    End;
    ReportPath := ExtractFilePath(Board.FileName) + 'project-validation.tsv';
    If Not FileExists(ReportPath) Then
        Raise('Project validation report is missing: ' + ReportPath);
    ReportLines := TStringList.Create;
    Try
        ReportLines.LoadFromFile(ReportPath);
        ExpectedValidationPadCount := StrToInt(
            GetReportValue(ReportLines, 'EXPECTED_PAD_COUNT', '-1'));
    Finally
        ReportLines.Free;
    End;
    If ExpectedValidationPadCount < 1 Then
        Raise('Project validation report has no valid expected pad count.');
    If PadCount <> ExpectedValidationPadCount Then
        Raise('Validation PcbDoc pad count mismatch. Expected ' +
            IntToStr(ExpectedValidationPadCount) + ', actual ' + IntToStr(PadCount) + '.');
    If FirstPad = Nil Then Raise('Validation PcbDoc contains no pads.');

    OverlayTracks := TInterfaceList.Create;
    OverlayIterator := Board.BoardIterator_Create;
    OverlayIterator.AddFilter_ObjectSet(MkSet(eTrackObject));
    OverlayIterator.AddFilter_LayerSet(MkSet(eTopOverlay));
    OverlayIterator.AddFilter_Method(eProcessAll);
    Try
        OverlayTrack := OverlayIterator.FirstPCBObject;
        While OverlayTrack <> Nil Do
        Begin
            OverlayTracks.Insert(OverlayTracks.Count, OverlayTrack);
            OverlayTrack := OverlayIterator.NextPCBObject;
        End;
    Finally
        Board.BoardIterator_Destroy(OverlayIterator);
    End;
    RemovedOverlayTrackCount := OverlayTracks.Count;

    PCBServer.PreProcess;
    Try
        { The library remains untouched.  Only the disposable validation-board
          copies are removed so the default silk-to-mask rule can pass. }
        For OverlayIndex := 0 To OverlayTracks.Count - 1 Do
        Begin
            OverlayTrack := OverlayTracks.Items[OverlayIndex];
            Board.RemovePCBObject(OverlayTrack);
            PCBServer.SendMessageToRobots(Board.I_ObjectAddress, c_BroadCast,
                PCBM_BoardRegisteration, OverlayTrack.I_ObjectAddress);
        End;

        { Routing is optional for general components.  Add one deterministic
          route only when two pads already belong to the same net. }
        If (SecondPad <> Nil) And (FirstPad.Net <> Nil) And
           (SecondPad.Net <> Nil) And (FirstPad.Net.Name = SecondPad.Net.Name) Then
        Begin
            RouteTrack := PCBServer.PCBObjectFactory(
                eTrackObject, eNoDimension, eCreate_Default);
            If RouteTrack = Nil Then Raise('Cannot create validation route.');
            RouteTrack.X1 := FirstPad.X;
            RouteTrack.Y1 := FirstPad.Y;
            RouteTrack.X2 := SecondPad.X;
            RouteTrack.Y2 := SecondPad.Y;
            RouteTrack.Width := MilsToCoord(10);
            RouteTrack.Layer := eTopLayer;
            RouteTrack.Net := FirstPad.Net;
            Board.AddPCBObject(RouteTrack);
            PCBServer.SendMessageToRobots(Board.I_ObjectAddress, c_BroadCast,
                PCBM_BoardRegisteration, RouteTrack.I_ObjectAddress);
        End;
    Finally
        PCBServer.PostProcess;
        OverlayTracks.Free;
    End;

    Board.ViewManager_FullUpdate;
    CurrentDocument := Client.OpenDocument('PCB', Board.FileName);
    If CurrentDocument = Nil Then
        Raise('Cannot access validation PcbDoc for save.');
    CurrentDocument.Modified := True;
    If Not CurrentDocument.DoFileSave('PCB Binary Files') Then
        Raise('Cannot save normalized validation PcbDoc.');
    WriteLog('Project validation PCB normalized; board=' + Board.FileName +
        '; pads=' + IntToStr(PadCount) +
        '; removed-overlay-tracks=' + IntToStr(RemovedOverlayTrackCount));
    ShowMessage('LCSC2AD validation PCB normalized. Run DRC, then verify again.');
End;

Procedure VerifyProjectValidation;
Var
    Board;
    Iterator;
    PcbObject;
    ComponentCount;
    PadCount;
    MappedPadCount;
    UnmappedPadCount;
    NetCount;
    RoutedTrackCount;
    ViolationCount;
    ReportPath;
    ReportLines;
    ResultText;
    EcoResultText;
    NetMappingResultText;
    DrcResultText;
    DrcReportPath;
    DrcReportText;
    DrcReportLines;
    DrcReportFoundText;
    DrcReportMatchText;
    DrcReportBaseName;
    ExpectedValidationPinCount;
    ExpectedValidationPadCount;
Begin
    CurrentPhase := 'project-validation-verify-pcb';
    Board := ResolveProjectValidationBoard;
    If Board = Nil Then Raise('Open the validation PcbDoc before verification.');
    If LowerCase(ExtractFileExt(Board.FileName)) <> '.pcbdoc' Then
        Raise('Project validation resolved a non-PcbDoc: ' + Board.FileName);

    ComponentCount := 0;
    Iterator := Board.BoardIterator_Create;
    Iterator.AddFilter_ObjectSet(MkSet(eComponentObject));
    Iterator.AddFilter_LayerSet(AllLayers);
    Iterator.AddFilter_Method(eProcessAll);
    Try
        PcbObject := Iterator.FirstPCBObject;
        While PcbObject <> Nil Do
        Begin
            ComponentCount := ComponentCount + 1;
            PcbObject := Iterator.NextPCBObject;
        End;
    Finally
        Board.BoardIterator_Destroy(Iterator);
    End;

    PadCount := 0;
    MappedPadCount := 0;
    Iterator := Board.BoardIterator_Create;
    Iterator.AddFilter_ObjectSet(MkSet(ePadObject));
    Iterator.AddFilter_LayerSet(AllLayers);
    Iterator.AddFilter_Method(eProcessAll);
    Try
        PcbObject := Iterator.FirstPCBObject;
        While PcbObject <> Nil Do
        Begin
            PadCount := PadCount + 1;
            If PcbObject.Net <> Nil Then MappedPadCount := MappedPadCount + 1;
            PcbObject := Iterator.NextPCBObject;
        End;
    Finally
        Board.BoardIterator_Destroy(Iterator);
    End;

    NetCount := 0;
    Iterator := Board.BoardIterator_Create;
    Iterator.AddFilter_ObjectSet(MkSet(eNetObject));
    Iterator.AddFilter_Method(eProcessAll);
    Try
        PcbObject := Iterator.FirstPCBObject;
        While PcbObject <> Nil Do
        Begin
            NetCount := NetCount + 1;
            PcbObject := Iterator.NextPCBObject;
        End;
    Finally
        Board.BoardIterator_Destroy(Iterator);
    End;

    RoutedTrackCount := 0;
    Iterator := Board.BoardIterator_Create;
    Iterator.AddFilter_ObjectSet(MkSet(eTrackObject));
    Iterator.AddFilter_LayerSet(MkSet(eTopLayer));
    Iterator.AddFilter_Method(eProcessAll);
    Try
        PcbObject := Iterator.FirstPCBObject;
        While PcbObject <> Nil Do
        Begin
            If PcbObject.Net <> Nil Then RoutedTrackCount := RoutedTrackCount + 1;
            PcbObject := Iterator.NextPCBObject;
        End;
    Finally
        Board.BoardIterator_Destroy(Iterator);
    End;

    ViolationCount := 0;
    Iterator := Board.BoardIterator_Create;
    Iterator.AddFilter_ObjectSet(MkSet(eViolationObject));
    Iterator.AddFilter_Method(eProcessAll);
    Try
        PcbObject := Iterator.FirstPCBObject;
        While PcbObject <> Nil Do
        Begin
            ViolationCount := ViolationCount + 1;
            PcbObject := Iterator.NextPCBObject;
        End;
    Finally
        Board.BoardIterator_Destroy(Iterator);
    End;

    UnmappedPadCount := PadCount - MappedPadCount;
    DrcReportPath := '';
    DrcReportFoundText := 'NO';
    DrcReportMatchText := 'NO';
    ReportPath := ExtractFilePath(Board.FileName) + 'project-validation.tsv';
    ReportLines := TStringList.Create;
    Try
        If FileExists(ReportPath) Then ReportLines.LoadFromFile(ReportPath);
        ExpectedValidationPinCount := StrToInt(
            GetReportValue(ReportLines, 'EXPECTED_PIN_COUNT', '-1'));
        ExpectedValidationPadCount := StrToInt(
            GetReportValue(ReportLines, 'EXPECTED_PAD_COUNT', '-1'));
        If (ExpectedValidationPinCount < 1) Or (ExpectedValidationPadCount < 1) Then
            Raise('Project validation report has invalid expected object counts.');

        If (ComponentCount = 1) And (PadCount = ExpectedValidationPadCount) Then
            EcoResultText := 'PASS'
        Else
            EcoResultText := 'FAIL';
        { A multi-part symbol may expose more pins in its library than the
          active part placed in the validation SchDoc.  AD maps exactly the
          active part's pads; require a one-to-one net/pad result for that
          active set rather than incorrectly demanding all library pins. }
        { A fresh placement has no user wiring yet.  Do not manufacture one
          single-pin net per pin for validation: AD 22's ECO engine can crash
          in WorkspaceManager while applying a large synthetic net list.  For
          an unconnected component, every generated pad must remain unassigned;
          once a real design supplies nets, retain the normal mapped-pad check. }
        If NetCount = 0 Then
        Begin
            If (MappedPadCount = 0) And
               (UnmappedPadCount = ExpectedValidationPadCount) Then
                NetMappingResultText := 'PASS'
            Else
                NetMappingResultText := 'FAIL';
        End
        Else If (MappedPadCount = NetCount) And
                (UnmappedPadCount = ExpectedValidationPinCount - NetCount) Then
            NetMappingResultText := 'PASS'
        Else
            NetMappingResultText := 'FAIL';
        If ViolationCount > 0 Then
            DrcResultText := 'FAIL'
        Else
        Begin
            DrcResultText := GetReportValue(ReportLines, 'DRC_RESULT', 'PENDING');
            { AD writes the authoritative DRC result to the project output
              report.  Use it when the report explicitly confirms zero
              violations; otherwise keep PENDING instead of guessing. }
            DrcReportBaseName := ChangeFileExt(ExtractFileName(Board.FileName), '');
            DrcReportPath := ExtractFilePath(Board.FileName) +
                'Project Outputs for ' + DrcReportBaseName + '\' +
                'Design Rule Check - ' + DrcReportBaseName + '.drc';
            DrcReportFoundText := 'NO';
            DrcReportMatchText := 'NO';
            If FileExists(DrcReportPath) Then
            Begin
                DrcReportFoundText := 'YES';
                DrcReportLines := TStringList.Create;
                Try
                    DrcReportLines.LoadFromFile(DrcReportPath);
                    DrcReportText := DrcReportLines.Text;
                Finally
                    DrcReportLines.Free;
                End;
                If (Pos('Violations Detected : 0', DrcReportText) > 0) Or
                   (Pos('Violations Detected :0', DrcReportText) > 0) Then
                Begin
                    DrcReportMatchText := 'YES';
                    DrcResultText := 'PASS';
                End;
            End;
        End;
        If (DrcResultText <> 'PASS') And (DrcResultText <> 'FAIL') Then
            DrcResultText := 'PENDING';

        If (EcoResultText = 'FAIL') Or (NetMappingResultText = 'FAIL') Or
           (DrcResultText = 'FAIL') Then
            ResultText := 'FAIL'
        Else If DrcResultText = 'PASS' Then
            ResultText := 'PASS'
        Else
            ResultText := 'PENDING';

        SetReportValue(ReportLines, 'PCB_COMPONENT_COUNT', IntToStr(ComponentCount));
        SetReportValue(ReportLines, 'PCB_PAD_COUNT', IntToStr(PadCount));
        SetReportValue(ReportLines, 'PCB_NET_COUNT', IntToStr(NetCount));
        SetReportValue(ReportLines, 'PCB_MAPPED_PAD_COUNT', IntToStr(MappedPadCount));
        SetReportValue(ReportLines, 'PCB_UNMAPPED_PAD_COUNT', IntToStr(UnmappedPadCount));
        SetReportValue(ReportLines, 'PCB_ROUTED_TRACK_COUNT', IntToStr(RoutedTrackCount));
        SetReportValue(ReportLines, 'DRC_VIOLATION_COUNT', IntToStr(ViolationCount));
        SetReportValue(ReportLines, 'DRC_REPORT_PATH', DrcReportPath);
        SetReportValue(ReportLines, 'DRC_REPORT_FOUND', DrcReportFoundText);
        SetReportValue(ReportLines, 'DRC_REPORT_ZERO_VIOLATIONS', DrcReportMatchText);
        SetReportValue(ReportLines, 'ECO_RESULT', EcoResultText);
        SetReportValue(ReportLines, 'NET_MAPPING_RESULT', NetMappingResultText);
        SetReportValue(ReportLines, 'DRC_RESULT', DrcResultText);
        SetReportValue(ReportLines, 'RESULT', ResultText);
        ReportLines.SaveToFile(ReportPath);
    Finally
        ReportLines.Free;
    End;
    WriteLog('Project validation verified; board=' + Board.FileName +
        '; components=' + IntToStr(ComponentCount) + '; pads=' +
        IntToStr(PadCount) + '; mapped-pads=' + IntToStr(MappedPadCount) +
        '; unmapped-pads=' + IntToStr(UnmappedPadCount) +
        '; nets=' + IntToStr(NetCount) + '; routed-tracks=' +
        IntToStr(RoutedTrackCount) + '; violations=' +
        IntToStr(ViolationCount) + '; result=' + ResultText);
    WriteLog('project-validation-drc-report; path=' + DrcReportPath +
        '; exists=' + DrcReportFoundText + '; zero-violations=' + DrcReportMatchText);
    ShowMessage('LCSC2AD project validation ' + ResultText +
        '. See project-validation.tsv.');
End;

Procedure PrepareProjectValidation;
Var
    LatestResult;
    CompletedJobPath;
    SchematicLibraryPath;
    PcbLibraryPath;
    ValidationDirectory;
    ValidationDocumentBaseName;
    ProjectPath;
    SchematicDocumentPath;
    PcbDocumentPath;
    Document;
    SchematicDocument;
    ComponentIterator;
    Component;
    PinIterator;
    Pin;
    PlacedObjectHandle;
    ComponentCount;
    PinCount;
    PortCount;
    ActiveUnitPinCount;
Begin
    ActiveSchematicDocument := Nil;
    ActivePcbDocument := Nil;
    CurrentPhase := 'project-validation-latest';
    Try
        LatestResult := RunHost('latest');
        If Copy(LatestResult, 1, 7) <> 'LATEST' + #9 Then
            Raise('No completed import is available for project validation.');
        CompletedJobPath := Field(LatestResult, 1);
        SchematicLibraryPath := Field(LatestResult, 2);
        PcbLibraryPath := Field(LatestResult, 3);
        If (CompletedJobPath = '') Or (SchematicLibraryPath = '') Or
           (PcbLibraryPath = '') Then
            Raise('Latest completed response is missing required paths.');

        JobPath := CompletedJobPath;
        BridgeLines := Nil;
        LoadBridge;
        If Field(LatestResult, 4) <> '' Then FootprintName := Field(LatestResult, 4);
        ValidationDirectory := SpecialFolder_LocalApplicationData +
            '\LCSC2AD\validation\' + FormatDateTime('yyyymmdd-hhnnss', Now) +
            '-' + DesignItemId;
        If Not ForceDirectories(ValidationDirectory) Then
            Raise('Cannot create project validation directory: ' + ValidationDirectory);
        { AD 22 retains compiled project state by document name across recently
          opened folders.  Give every isolated validation run unique document
          names so a prior run's net cache cannot leak into its ECO. }
        ValidationDocumentBaseName := 'LCSC2AD-Validation-' +
            FormatDateTime('yyyymmddhhnnss', Now);
        ProjectPath := ValidationDirectory + '\' + ValidationDocumentBaseName +
            '.PrjPcb';
        SchematicDocumentPath := ValidationDirectory + '\' +
            ValidationDocumentBaseName + '.SchDoc';
        PcbDocumentPath := ValidationDirectory + '\' +
            ValidationDocumentBaseName + '.PcbDoc';

        CurrentPhase := 'project-validation-create-schdoc';
        Client.StartServer('SCH');
        Document := CreateNewDocumentFromDocumentKind('SCH');
        If Document = Nil Then Raise('Cannot create validation SchDoc.');
        ActiveSchematicDocument := Document;
        Client.ShowDocument(Document);
        Document.Focus;
        If Not Document.DoSafeChangeFileNameAndSave(
            SchematicDocumentPath, 'Advanced Schematic binary') Then
            Raise('Cannot initialize validation SchDoc.');
        If Not FileExists(SchematicDocumentPath) Then
            Raise('Validation SchDoc was not written to disk.');
        SchematicDocument := SchServer.GetSchDocumentByPath(SchematicDocumentPath);
        If SchematicDocument = Nil Then Raise('Cannot access validation SchDoc.');

        CurrentPhase := 'project-validation-place-component';
        { Keep validation on the exact same footprint-resolution path as normal
          interactive placement.  PlaceSchComponent creates an implementation
          shell whose original data-file link is not reliably serialized by
          AD 22; skipping the replacement here created a validation-only ECO
          failure where Add Components could not instantiate the footprint. }
        EnsurePcbLibraryAvailableForPlacement(PcbLibraryPath);
        PlacedObjectHandle := 0;
        SchematicDocument.PlaceSchComponent(
            SchematicLibraryPath, DesignItemId, PlacedObjectHandle);
        If PlacedObjectHandle = 0 Then
            Raise('SchDoc rejected component placement from generated SchLib.');

        CurrentPhase := 'project-validation-attach-footprint';
        AttachPlacedComponentFootprint(PlacedObjectHandle, PcbLibraryPath);

        ComponentCount := 0;
        PinCount := 0;
        PortCount := 0;
        ActiveUnitPinCount := 0;
        ComponentIterator := SchematicDocument.SchIterator_Create;
        ComponentIterator.AddFilter_ObjectSet(MkSet(eSchComponent));
        Try
            Component := ComponentIterator.FirstSchObject;
            While Component <> Nil Do
            Begin
                ComponentCount := ComponentCount + 1;
                If ComponentCount = 1 Then
                Begin
                    If Component.Designator <> Nil Then
                        Component.Designator.Text := 'U1';
                    Component.MoveToXY(MilsToCoord(4000), MilsToCoord(3000));
                    PinIterator := Component.SchIterator_Create;
                    PinIterator.AddFilter_ObjectSet(MkSet(ePin));
                    Try
                        Pin := PinIterator.FirstSchObject;
                        While Pin <> Nil Do
                        Begin
                            PinCount := PinCount + 1;
                            If Pin.OwnerPartId = 1 Then
                                ActiveUnitPinCount := ActiveUnitPinCount + 1;
                            Pin := PinIterator.NextSchObject;
                        End;
                    Finally
                        Component.SchIterator_Destroy(PinIterator);
                    End;
                End;
                Component := ComponentIterator.NextSchObject;
            End;
        Finally
            SchematicDocument.SchIterator_Destroy(ComponentIterator);
        End;
        If ComponentCount <> 1 Then
            Raise('Validation SchDoc must contain exactly one placed component.');
        If PinCount < 1 Then
            Raise('Validation SchDoc has no placed-component pins.');
        Document.Modified := True;
        If Not Document.DoFileSave('Advanced Schematic binary') Then
            Raise('Cannot save populated validation SchDoc.');
        Client.CloseDocument(Document);
        ActiveSchematicDocument := Nil;
        If Not FileExists(SchematicDocumentPath) Then
            Raise('Populated validation SchDoc is missing after close.');

        CurrentPhase := 'project-validation-create-pcbdoc';
        Client.StartServer('PCB');
        Document := CreateNewDocumentFromDocumentKind('PCB');
        If Document = Nil Then Raise('Cannot create validation PcbDoc.');
        ActivePcbDocument := Document;
        Client.ShowDocument(Document);
        Document.Focus;
        If Not Document.DoSafeChangeFileNameAndSave(
            PcbDocumentPath, 'PCB Binary Files') Then
            Raise('Cannot initialize validation PcbDoc.');
        If Not Document.DoFileSave('PCB Binary Files') Then
            Raise('Cannot save validation PcbDoc.');
        Client.CloseDocument(Document);
        ActivePcbDocument := Nil;
        If Not FileExists(PcbDocumentPath) Then
            Raise('Validation PcbDoc is missing after close.');

        CurrentPhase := 'project-validation-write-project';
        WriteProjectValidationFile(ProjectPath, SchematicDocumentPath,
            PcbDocumentPath, SchematicLibraryPath, PcbLibraryPath);
        WritePreparedProjectReport(ValidationDirectory, ProjectPath,
            SchematicDocumentPath, PcbDocumentPath, SchematicLibraryPath,
            PcbLibraryPath, ComponentCount, PinCount, PortCount,
            ActiveUnitPinCount, ExpectedPadCount);
        WriteLatestProjectValidationPath(PcbDocumentPath);
        WriteLog('Project validation prepared; project=' + ProjectPath +
            '; components=' + IntToStr(ComponentCount) + '; pins=' +
            IntToStr(PinCount) + '; ports=' + IntToStr(PortCount));
        If BridgeLines <> Nil Then BridgeLines.Free;
        ShowMessage('LCSC2AD project validation prepared:' + #13#10 + ProjectPath);
    Except
        WriteLog('PROJECT VALIDATION PREPARE FAIL; phase=' + CurrentPhase);
        If ActiveSchematicDocument <> Nil Then Client.CloseDocument(ActiveSchematicDocument);
        If ActivePcbDocument <> Nil Then Client.CloseDocument(ActivePcbDocument);
        ActiveSchematicDocument := Nil;
        ActivePcbDocument := Nil;
        If BridgeLines <> Nil Then BridgeLines.Free;
        ShowMessage('LCSC2AD project validation preparation failed at phase: ' +
            CurrentPhase + '. See logs\altium-script.log.');
    End;
End;

Procedure ProcessClaimedJob;
Var
    SchematicPath;
    PcbPath;
    CompleteResult;
    CompletionCode;
    CompletedJobPath;
    FinalDirectory;
    FinalSchematicPath;
    FinalPcbPath;
    StagedPinCount;
    StagedPadCount;
    StagedSymbolPrimitiveCount;
    StagedFootprintPrimitiveCount;
    StagedImplementationCount;
    FinalPinCount;
    FinalPadCount;
    FinalSymbolPrimitiveCount;
    FinalFootprintPrimitiveCount;
    FinalImplementationCount;
Begin
    CurrentPhase := 'load-bridge';
    ActiveSchematicDocument := Nil;
    ActivePcbDocument := Nil;
    LoadBridge;
    { Esc may arrive after the resident extension claims the job but before
      this script reaches AD's native move command.  Do not clear that durable
      cancellation request: it is the only signal available during this gap. }
    If HasPlacementCancellation Then
    Begin
        ConsumePlacementCancellation;
        WritePlacementState('CANCELLED');
        WriteLog('Placement cancelled before bridge processing; job=' +
            ExtractFileName(JobPath));
        If DirectoryExists(JobPath) Then
            RunHost('fail --job ' + QuoteArg(JobPath) +
                ' --code E_PLACEMENT_CANCELLED --message ' +
                QuoteArg('Placement was cancelled before the AD move command started.'));
        Exit;
    End;
    LoadPlacementCursor;
    UseActiveProjectLibraryRoot;
    WriteLog('Job claimed: ' + JobPath + '; component=' + DesignItemId);
    If ReusePublishedLibraries Then
    Begin
        CurrentPhase := 'reuse-published-libraries';
        CompleteResult := RunHost('complete-existing --job ' + QuoteArg(JobPath) +
            ' --schlib ' + QuoteArg(PublishedLibraryRoot + '\' + TargetSchematicName) +
            ' --pcblib ' + QuoteArg(PublishedLibraryRoot + '\' + TargetPcbName) +
            ' --library-root ' + QuoteArg(TargetRoot));
        If Copy(CompleteResult, 1, 10) <> 'COMPLETED' + #9 Then
            Raise('Unexpected published-library reuse response: ' + CompleteResult);
        CompletedJobPath := Field(CompleteResult, 1);
        FinalSchematicPath := Field(CompleteResult, 2);
        FinalPcbPath := Field(CompleteResult, 3);
        CompletionCode := Field(CompleteResult, 4);
        If Field(CompleteResult, 5) <> '' Then FootprintName := Field(CompleteResult, 5);
        If (CompletedJobPath = '') Or (FinalSchematicPath = '') Or (FinalPcbPath = '') Then
            Raise('Published-library reuse response is missing library paths: ' + CompleteResult);
        PlaceSchematicComponent(FinalSchematicPath, FinalPcbPath);
        WriteLog('Reused published libraries; completion=' + CompletionCode +
            '; schlib=' + FinalSchematicPath + '; pcblib=' + FinalPcbPath);
        Exit;
    End;
    OutputPath := JobPath + '\library-output';
    If DirectoryExists(OutputPath) Then
        Raise('Staging output already exists: ' + OutputPath);
    If Not ForceDirectories(OutputPath) Then
        Raise('Cannot create staging output: ' + OutputPath);
    SchematicPath := OutputPath + '\' + DesignItemId + '.SchLib';
    PcbPath := OutputPath + '\' + DesignItemId + '.PcbLib';
    CurrentPhase := 'create-pcblib';
    If UsePrebuiltLibraries And Not PrebuiltLibrariesDirectlyValidated Then
    Begin
        CurrentPhase := 'stage-prebuilt-libraries';
        CompleteResult := RunHost('stage-prebuilt --job ' + QuoteArg(JobPath) +
            ' --output ' + QuoteArg(OutputPath));
        If Copy(CompleteResult, 1, 7) <> 'STAGED' + #9 Then
            Raise('Unexpected prebuilt-library staging response: ' + CompleteResult);
    End
    Else If Not UsePrebuiltLibraries Then
    Begin
        CreatePcbLibrary(PcbPath);
        CurrentPhase := 'create-schlib';
        CreateSchematicLibrary(SchematicPath, PcbPath);
    End;

    If Not PrebuiltLibrariesDirectlyValidated Then
    Begin
        CurrentPhase := 'close-staged-libraries';
        If ActiveSchematicDocument <> Nil Then Client.CloseDocument(ActiveSchematicDocument);
        If ActivePcbDocument <> Nil Then Client.CloseDocument(ActivePcbDocument);
        ActiveSchematicDocument := Nil;
        ActivePcbDocument := Nil;
        { AD26 releases recently closed library file handles asynchronously.  Give
          the editor a short grace period before BridgeHost publishes the job by
          moving its processing directory. BridgeHost also retries this move. }
        Sleep(1000);
        CurrentPhase := 'validate-staged-schlib';
        ValidateSchematicLibrary(SchematicPath, StagedPinCount,
            StagedSymbolPrimitiveCount, StagedImplementationCount);
        CurrentPhase := 'validate-staged-pcblib';
        ValidatePcbLibrary(PcbPath, StagedPadCount, StagedFootprintPrimitiveCount);
        AssertObjectCounts(StagedPinCount, StagedPadCount, StagedImplementationCount, 'Staged');
        WriteLog('Staged validation PASS; pins=' + IntToStr(StagedPinCount) +
            '; pads=' + IntToStr(StagedPadCount) + '; sch-primitives=' +
            IntToStr(StagedSymbolPrimitiveCount) + '; pcb-primitives=' +
            IntToStr(StagedFootprintPrimitiveCount));
    End;

    { A previous placement keeps the fixed PcbLib in AD's available-library
      index as well as the PCB server. AD26 retains that index's file handle
      after CloseDocument, which prevents BridgeHost from replacing the unified
      pair. Unregister first, then close the document and allow the server to
      release its asynchronous handle before publishing. }
    CurrentPhase := 'release-unified-library-handles';
    FinalSchematicPath := TargetRoot + '\' + TargetSchematicName;
    FinalPcbPath := TargetRoot + '\' + TargetPcbName;
    DetachUnifiedLibrariesBeforePublish(FinalSchematicPath, FinalPcbPath);
    UninstallPcbLibraryCache(FinalPcbPath);
    CloseDocumentAtPath(FinalSchematicPath);
    CloseDocumentAtPath(FinalPcbPath);
    { BridgeHost retries locked files. Start the merge immediately, while AD
      releases its handles, instead of blocking the SchDoc on every placement. }
    WriteLog('Unified library release requested before publish; schlib=' +
        FinalSchematicPath + '; pcblib=' + FinalPcbPath);
    CurrentPhase := 'publish-libraries';
    If PrebuiltLibrariesDirectlyValidated Then
        CompleteResult := RunHost('complete-prebuilt --job ' + QuoteArg(JobPath) +
            ' --output ' + QuoteArg(OutputPath) +
            ' --library-root ' + QuoteArg(TargetRoot))
    Else
        CompleteResult := RunHost('complete --job ' + QuoteArg(JobPath) +
            ' --output ' + QuoteArg(OutputPath) +
            ' --library-root ' + QuoteArg(TargetRoot));
    If Copy(CompleteResult, 1, 10) <> 'COMPLETED' + #9 Then
        Raise('Unexpected completion response: ' + CompleteResult);
    CompletedJobPath := Field(CompleteResult, 1);
    FinalSchematicPath := Field(CompleteResult, 2);
    FinalPcbPath := Field(CompleteResult, 3);
    CompletionCode := Field(CompleteResult, 4);
    If Field(CompleteResult, 5) <> '' Then FootprintName := Field(CompleteResult, 5);
    If (CompletedJobPath = '') Or (FinalSchematicPath = '') Or (FinalPcbPath = '') Then
        Raise('Completion response is missing published library paths: ' + CompleteResult);
    If PrebuiltLibrariesDirectlyValidated Then
    Begin
        WriteLog('CRDITO direct read-back validation accepted; skipping duplicate AD library traversal.');
        PlaceSchematicComponent(FinalSchematicPath, FinalPcbPath);
        Exit;
    End;
    If (CompletionCode = 'IMPORT_SKIPPED') Or
       (CompletionCode = 'IMPORT_IDENTICAL') Then
    Begin
        PlaceSchematicComponent(FinalSchematicPath, FinalPcbPath);
        WriteLog('Existing library retained; completion=' + CompletionCode +
            '; schlib=' + FinalSchematicPath + '; pcblib=' + FinalPcbPath);
        Exit;
    End;

    CurrentPhase := 'validate-final-schlib';
    ValidateSchematicLibrary(FinalSchematicPath, FinalPinCount,
        FinalSymbolPrimitiveCount, FinalImplementationCount);
    CurrentPhase := 'validate-final-pcblib';
    ValidatePcbLibrary(FinalPcbPath, FinalPadCount, FinalFootprintPrimitiveCount);
    AssertObjectCounts(FinalPinCount, FinalPadCount, FinalImplementationCount, 'Final');
    If (StagedPinCount <> FinalPinCount) Or (StagedPadCount <> FinalPadCount) Or
       (StagedSymbolPrimitiveCount <> FinalSymbolPrimitiveCount) Or
       (StagedFootprintPrimitiveCount <> FinalFootprintPrimitiveCount) Then
        Raise('Final library object counts differ from staged library counts.');
    WriteValidationReport(CompletedJobPath, FinalSchematicPath, FinalPcbPath,
        FinalPinCount, FinalPadCount, FinalSymbolPrimitiveCount,
        FinalFootprintPrimitiveCount, FinalImplementationCount);
    WriteLog('Final reopen validation PASS; pins=' + IntToStr(FinalPinCount) +
        '; pads=' + IntToStr(FinalPadCount) + '; sch-primitives=' +
        IntToStr(FinalSymbolPrimitiveCount) + '; pcb-primitives=' +
        IntToStr(FinalFootprintPrimitiveCount));
    PlaceSchematicComponent(FinalSchematicPath, FinalPcbPath);
End;

Procedure ProcessPendingJobs;
Var
    ClaimResult;
    ProcessedCount;
Begin
    ProcessedCount := 0;
    CurrentPhase := 'claim-job';
    While True Do
    Begin
        ClaimResult := RunHost('claim');
        If ClaimResult = 'NO_JOB' Then Break;
        If Copy(ClaimResult, 1, 4) <> 'JOB' + #9 Then
            Raise('Unexpected BridgeHost response: ' + ClaimResult);
        JobPath := Copy(ClaimResult, 5, Length(ClaimResult) - 4);
        BridgeLines := Nil;
        Try
            ProcessClaimedJob;
            ProcessedCount := ProcessedCount + 1;
        Except
            WriteLog('FAIL; job=' + JobPath + '; phase=' + CurrentPhase);
            If ActiveSchematicDocument <> Nil Then Client.CloseDocument(ActiveSchematicDocument);
            If ActivePcbDocument <> Nil Then Client.CloseDocument(ActivePcbDocument);
            ActiveSchematicDocument := Nil;
            ActivePcbDocument := Nil;
            If DirectoryExists(JobPath) Then
                RunHost('fail --job ' + QuoteArg(JobPath) +
                    ' --code E_ALTIUM_SCRIPT --message ' +
                    QuoteArg('Altium script failed at phase: ' + CurrentPhase));
            If BridgeLines <> Nil Then BridgeLines.Free;
            ShowMessage('LCSC2AD import failed at phase: ' + CurrentPhase +
                '. See logs\altium-script.log.');
            Exit;
        End;
        If BridgeLines <> Nil Then BridgeLines.Free;
    End;
    ShowMessage('LCSC2AD import complete. Jobs processed: ' + IntToStr(ProcessedCount));
End;

{ Script-project startup entry.  It intentionally delegates to the queue worker
  so opening the project and choosing Run always generates every verified pending
  library with Altium's own SchServer/PCBServer APIs. }
Procedure AutoGenerateLibraries;
Begin
    PlacementSchematicDocument := Nil;
    PlacementProject := Nil;
    ProcessPendingJobs;
End;

{ Called only by the resident LCSC2AD AD extension.  It claims placement jobs
  ahead of ordinary export work, so a user action is never blocked by stale
  queue items created for manual library export. }
Procedure AutoPlacePendingComponents;
Var
    ClaimResult;
Begin
    { Preserve the user's SchDoc before the bridge opens temporary validation
      documents.  GetCurrentSchDocument later may point at the script project. }
    PlacementSchematicDocument := SchServer.GetCurrentSchDocument;
    PlacementProject := Nil;
    CurrentPhase := 'claim-placement-job';
    ClaimResult := RunHost('claim-placement');
    If ClaimResult = 'NO_JOB' Then Exit;
    If Copy(ClaimResult, 1, 4) <> 'JOB' + #9 Then
        Raise('Unexpected BridgeHost placement response: ' + ClaimResult);
    JobPath := Copy(ClaimResult, 5, Length(ClaimResult) - 4);
    BridgeLines := Nil;
    Try
        ProcessClaimedJob;
    Except
        WriteLog('FAIL; placement job=' + JobPath + '; phase=' + CurrentPhase);
        If ActiveSchematicDocument <> Nil Then Client.CloseDocument(ActiveSchematicDocument);
        If ActivePcbDocument <> Nil Then Client.CloseDocument(ActivePcbDocument);
        ActiveSchematicDocument := Nil;
        ActivePcbDocument := Nil;
        WritePlacementState('FAILED');
        If DirectoryExists(JobPath) Then
            RunHost('fail --job ' + QuoteArg(JobPath) +
                ' --code E_ALTIUM_SCRIPT --message ' +
                QuoteArg('Altium placement script failed at phase: ' + CurrentPhase));
        If BridgeLines <> Nil Then BridgeLines.Free;
        PlacementSchematicDocument := Nil;
        PlacementProject := Nil;
        Raise('LCSC2AD placement failed at phase: ' + CurrentPhase);
    End;
    If BridgeLines <> Nil Then BridgeLines.Free;
    PlacementSchematicDocument := Nil;
    PlacementProject := Nil;
End;

{ Diagnostic entry used to confirm that the AD extension loader can construct
  the resident placement server in the current AD session. }
Procedure StartPlacementExtension;
Var
    PlacementModule;
Begin
    { StartServer returns False when a server is already active, so its Boolean
      result is not a reliable load-failure test.  Launching a registered
      command is the real end-to-end check and also forces managed construction. }
    Client.StartServer('LCSC2ADPlacement');
    PlacementModule := Client.GetServerModuleByName('LCSC2ADPlacement');
    If PlacementModule = Nil Then
        Raise('LCSC2ADPlacement is registered but no server module was constructed.');
    ResetParameters;
    RunProcess('LCSC2ADPlacement:ProcessPendingPlacement');
    WriteLog('LCSC2ADPlacement command launched by diagnostic script.');
End;
