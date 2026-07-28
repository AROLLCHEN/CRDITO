using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using DXP;

namespace CSharpPlugin
{

    /// <summary>
    /// A resident AD server module.  It deliberately contains no model-conversion
    /// code: the desktop application writes an atomic, validated job and AD's
    /// existing bridge remains the single authority that creates and reads back
    /// SchLib/PcbLib files before placement.
    /// </summary>
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public class PluginServerModule : ServerModule
    {
        private static readonly TimeSpan ScanInterval = TimeSpan.FromMilliseconds(300);
        private static readonly TimeSpan ArmedScanInterval = TimeSpan.FromMilliseconds(40);
        private static readonly TimeSpan SchematicClickLifetime = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan FailedDispatchRetryPeriod = TimeSpan.FromMinutes(1);
        private const int VkLButton = 0x01;
        private const int WhMouseLl = 14;
        private const int WmLButtonDown = 0x0201;
        private const uint GaRoot = 2;
        private const uint LlmhfInjected = 0x00000001;
        private const uint LlmhfLowerIlInjected = 0x00000002;
        private const int CanvasTopInset = 170;
        private const int CanvasSideInset = 120;
        private const int CanvasBottomInset = 32;
        private static readonly LowLevelMouseProc MouseHookCallback = OnMouseHook;
        private static IntPtr _mouseHook;
        private static long _lastSchematicClickUtcTicks;
        private static int _lastSchematicClickCanvasX;
        private static int _lastSchematicClickCanvasY;
        private static int _hostProcessId;
        private readonly IClient _client;
        private bool _dispatchInProgress;
        private DateTime _nextScanUtc = DateTime.MinValue;
        private string _lastDispatchedJob;
        private DateTime _lastDispatchUtc = DateTime.MinValue;
        private bool _lastDispatchFailed;
        private string _armedPlacementJob;
        private DateTime _armedPlacementNotBeforeUtc = DateTime.MinValue;
        private bool _leftButtonReleasedAfterArm;
        private bool _leftButtonWasDown;

        public PluginServerModule(IClient client, string moduleName)
            : base(client, moduleName)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _hostProcessId = Process.GetCurrentProcess().Id;
            InstallMouseHook();
            WriteDiagnostic("extension loaded");
            WriteDiagnostic("placement idle polling started; waiting for a SchDoc left click");
        }

        protected override IServerDocument NewDocumentInstance(string argKind, string argFileName) => null;

        protected override void ApplicationIdleImpl()
        {
            TryProcessPendingPlacement();
        }

        private void TryProcessPendingPlacement()
        {
            if (_dispatchInProgress || DateTime.UtcNow < _nextScanUtc || _client.IsQuitting())
            {
                return;
            }

            _nextScanUtc = DateTime.UtcNow + ScanInterval;
            try
            {
                // Scan the filesystem first. Calling into WorkspaceManager on every
                // idle tick is unsafe after the script opens and closes temporary
                // SchLib/PcbLib documents. Only query AD's current view when a new
                // placement request actually exists.
                var pendingJob = FindPendingPlacementJob();
                if (pendingJob is null || IsRecentlyDispatched(pendingJob))
                {
                    return;
                }

                ArmPlacementJob(pendingJob);
                _nextScanUtc = DateTime.UtcNow + ArmedScanInterval;

                if (!IsAutomaticPlacementReady())
                {
                    return;
                }

                TryCaptureSchematicClickFromButtonState();
                if (!TryConsumeRecentSchematicClick(
                        _armedPlacementNotBeforeUtc,
                        out var canvasClickPoint))
                {
                    return;
                }

                _dispatchInProgress = true;
                try
                {
                    _lastDispatchedJob = pendingJob;
                    _lastDispatchUtc = DateTime.UtcNow;
                    _lastDispatchFailed = false;
                    DispatchBridge(pendingJob, canvasClickPoint);
                }
                finally
                {
                    _dispatchInProgress = false;
                }
            }
            catch (Exception exception)
            {
                _lastDispatchFailed = true;
                _lastDispatchUtc = DateTime.UtcNow;
                WriteDiagnostic($"dispatch failure: {exception.GetType().Name}: {exception.Message}");
            }
        }

        protected override void InitializeCommands()
        {
            ((CommandLauncher)CommandLauncher).RegisterCommand("ProcessPendingPlacement", ProcessPendingPlacement);
        }

        private void ProcessPendingPlacement(IServerDocumentView context, ref string parameters)
        {
            if (!HasActiveSchematicDocument(context))
            {
                WriteDiagnostic("placement command ignored because no SchDoc is active");
                return;
            }

            // A manual command is an explicit user request. It must be able to
            // process the newest placement even when AD loaded this server lazily
            // after the desktop application had already created the job.
            var pendingJob = FindPendingPlacementJob();
            if (pendingJob is null)
            {
                return;
            }

            DispatchBridge(pendingJob, canvasClickPoint: null);
            _lastDispatchedJob = pendingJob;
            _lastDispatchUtc = DateTime.UtcNow;
            _lastDispatchFailed = false;
        }

        private string FindPendingPlacementJob()
        {
            var pendingRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LCSC2AD", "jobs", "pending");
            if (!Directory.Exists(pendingRoot))
            {
                return null;
            }

            foreach (var directory in Directory.EnumerateDirectories(pendingRoot).OrderByDescending(path => path, StringComparer.Ordinal))
            {
                if (!IsPlacementJob(directory))
                {
                    continue;
                }

                return directory;
            }

            return null;
        }

        private static bool IsPlacementJob(string directory)
        {
            var bridgePath = Path.Combine(directory, "altium-bridge.tsv");
            if (!File.Exists(bridgePath))
            {
                return false;
            }

            return File.ReadLines(bridgePath).Any(line =>
                string.Equals(line, "ACTION\tPLACE_SCHEMATIC", StringComparison.Ordinal));
        }

        private bool IsRecentlyDispatched(string jobPath) =>
            string.Equals(jobPath, _lastDispatchedJob, StringComparison.OrdinalIgnoreCase) &&
            DateTime.UtcNow - _lastDispatchUtc <
            (_lastDispatchFailed ? FailedDispatchRetryPeriod : TimeSpan.FromSeconds(4));

        private bool IsAutomaticPlacementReady()
        {
            if (!IsCurrentApplicationForeground())
            {
                return false;
            }

            // ApplicationIdle is raised while AD is still restoring its workspace.
            // Do not call ShowDocument from this path: doing so can start the bridge
            // before the shell has presented its main window and block AD startup.
            var currentView = _client.GetCurrentView();
            var document = currentView?.Internal_GetOwnerDocument() as IServerDocument;
            return IsSchematicDocument(document);
        }

        private void ArmPlacementJob(string jobPath)
        {
            if (string.Equals(jobPath, _armedPlacementJob, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var bridgePath = Path.Combine(jobPath, "altium-bridge.tsv");
            _armedPlacementJob = jobPath;
            _armedPlacementNotBeforeUtc = File.GetLastWriteTimeUtc(bridgePath);
            var buttonState = GetAsyncKeyState(VkLButton);
            _leftButtonWasDown = (buttonState & 0x8000) != 0;
            _leftButtonReleasedAfterArm = !_leftButtonWasDown;
            WriteDiagnostic($"placement job armed; waiting for a SchDoc left click after {_armedPlacementNotBeforeUtc:O}; job={Path.GetFileName(jobPath)}");
        }

        private static bool IsCurrentApplicationForeground()
        {
            var foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero)
            {
                return false;
            }

            GetWindowThreadProcessId(foreground, out var foregroundProcessId);
            return foregroundProcessId == (uint)_hostProcessId;
        }

        private static void InstallMouseHook()
        {
            if (_mouseHook != IntPtr.Zero)
            {
                return;
            }

            // WH_MOUSE_LL is global when threadId is zero. Supplying the host
            // executable module handle is required for Windows to route clicks
            // that occur while another process (the desktop app) is foreground.
            // A null module handle can return a hook handle but only observe the
            // installing thread on some AD/Windows combinations.
            var moduleHandle = GetModuleHandle(null);
            _mouseHook = SetWindowsHookEx(WhMouseLl, MouseHookCallback, moduleHandle, 0);
            if (_mouseHook == IntPtr.Zero)
            {
                WriteDiagnostic($"could not install schematic click hook; win32={Marshal.GetLastWin32Error()}");
                return;
            }

            WriteDiagnostic($"schematic click hook installed; module=0x{moduleHandle.ToInt64():X}; hook=0x{_mouseHook.ToInt64():X}");
        }

        private static IntPtr OnMouseHook(int code, IntPtr message, IntPtr data)
        {
            if (code >= 0 && message.ToInt64() == WmLButtonDown &&
                TryGetPhysicalMouseClick(data, out var point) &&
                TryGetSchematicCanvasPoint(point, out var canvasPoint))
            {
                // A low-level mouse hook runs before Windows activates the clicked
                // window. The canvas/process check above is sufficient and lets the
                // first click on a visible background AD canvas arm the placement.
                System.Threading.Interlocked.Exchange(ref _lastSchematicClickCanvasX, canvasPoint.X);
                System.Threading.Interlocked.Exchange(ref _lastSchematicClickCanvasY, canvasPoint.Y);
                System.Threading.Interlocked.Exchange(ref _lastSchematicClickUtcTicks, DateTime.UtcNow.Ticks);
            }

            return CallNextHookEx(_mouseHook, code, message, data);
        }

        private static bool TryGetPhysicalMouseClick(IntPtr data, out Point point)
        {
            point = default;
            if (data == IntPtr.Zero)
            {
                return false;
            }

            var mouse = Marshal.PtrToStructure<MsllHookStruct>(data);
            if ((mouse.Flags & (LlmhfInjected | LlmhfLowerIlInjected)) != 0)
            {
                return false;
            }

            point = mouse.Point;
            return true;
        }

        private static bool TryGetSchematicCanvasPoint(Point screenPoint, out Point canvasPoint)
        {
            canvasPoint = default;
            var clickedWindow = WindowFromPoint(screenPoint);
            var hostWindow = clickedWindow == IntPtr.Zero ? IntPtr.Zero : GetAncestor(clickedWindow, GaRoot);
            if (hostWindow == IntPtr.Zero)
            {
                return false;
            }

            var hostClientPoint = screenPoint;
            GetWindowThreadProcessId(hostWindow, out var hostProcessId);
            if (hostProcessId != (uint)_hostProcessId || !ScreenToClient(hostWindow, ref hostClientPoint) ||
                !GetClientRect(hostWindow, out var clientRect))
            {
                return false;
            }

            // The document tab strip, menus, toolbars and docking panels are all
            // part of AD's client area.  Only the central editor region can arm a
            // placement, so bringing AD forward or selecting a document tab does
            // not consume the pending task.
            var canvasLeft = clientRect.Left + CanvasSideInset;
            var canvasRight = clientRect.Right - CanvasSideInset;
            var canvasTop = clientRect.Top + CanvasTopInset;
            var canvasBottom = clientRect.Bottom - CanvasBottomInset;
            if (canvasRight <= canvasLeft || canvasBottom <= canvasTop ||
                hostClientPoint.X < canvasLeft || hostClientPoint.X >= canvasRight ||
                hostClientPoint.Y < canvasTop || hostClientPoint.Y >= canvasBottom)
            {
                return false;
            }

            // The lowest child window under a schematic click is the editor's
            // client surface. Its coordinate system is the one accepted by
            // ISCH_GraphicalViewZoomableInterface.ClientToSCHLocation.
            canvasPoint = screenPoint;
            return ScreenToClient(clickedWindow, ref canvasPoint);
        }

        private void TryCaptureSchematicClickFromButtonState()
        {
            var buttonState = GetAsyncKeyState(VkLButton);
            var isDown = (buttonState & 0x8000) != 0;
            var wasPressedSinceLastPoll = (buttonState & 0x0001) != 0;

            if (!_leftButtonReleasedAfterArm)
            {
                if (!isDown)
                {
                    _leftButtonReleasedAfterArm = true;
                }
                _leftButtonWasDown = isDown;
                return;
            }

            var isNewPress = wasPressedSinceLastPoll || (isDown && !_leftButtonWasDown);
            _leftButtonWasDown = isDown;
            if (!isNewPress || !GetCursorPos(out var screenPoint) ||
                !TryGetSchematicCanvasPoint(screenPoint, out var canvasPoint))
            {
                return;
            }

            System.Threading.Interlocked.Exchange(ref _lastSchematicClickCanvasX, canvasPoint.X);
            System.Threading.Interlocked.Exchange(ref _lastSchematicClickCanvasY, canvasPoint.Y);
            System.Threading.Interlocked.Exchange(ref _lastSchematicClickUtcTicks, DateTime.UtcNow.Ticks);
            WriteDiagnostic($"schematic canvas click captured by idle polling; client={canvasPoint.X},{canvasPoint.Y}");
        }

        private static bool TryConsumeRecentSchematicClick(DateTime notBeforeUtc, out Point canvasPoint)
        {
            canvasPoint = default;
            var ticks = System.Threading.Interlocked.Exchange(ref _lastSchematicClickUtcTicks, 0);
            if (ticks <= 0)
            {
                return false;
            }

            var clickedAtUtc = new DateTime(ticks, DateTimeKind.Utc);
            if (clickedAtUtc < notBeforeUtc || DateTime.UtcNow - clickedAtUtc > SchematicClickLifetime)
            {
                return false;
            }

            canvasPoint = new Point
            {
                X = System.Threading.Interlocked.CompareExchange(ref _lastSchematicClickCanvasX, 0, 0),
                Y = System.Threading.Interlocked.CompareExchange(ref _lastSchematicClickCanvasY, 0, 0)
            };
            WriteDiagnostic($"schematic canvas click consumed; client={canvasPoint.X},{canvasPoint.Y}; clicked={clickedAtUtc:O}");
            return true;
        }

        private bool HasActiveSchematicDocument(IServerDocumentView preferredView = null)
        {
            var currentView = preferredView ?? _client.GetCurrentView();
            var document = currentView?.Internal_GetOwnerDocument() as IServerDocument;
            if (IsSchematicDocument(document))
            {
                return true;
            }

            // The helper window becomes foreground when the user clicks Place.
            // AD may therefore report Home or another editor as its current view.
            // Bring the last schematic document back before dispatching so direct
            // placement does not require an extra click inside AD.
            var lastSchematic = _client.LastActiveDocumentOfType("SCH") ??
                                _client.LastActiveDocumentOfType("SchDoc");
            if (!IsSchematicDocument(lastSchematic))
            {
                return false;
            }

            _client.ShowDocument(lastSchematic);
            return true;
        }

        private static bool IsSchematicDocument(IServerDocument document)
        {
            if (document == null)
            {
                return false;
            }

            var kind = document.GetKind();
            var fileName = document.GetFileName();
            return string.Equals(kind, "SCH", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(kind, "SchDoc", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(Path.GetExtension(fileName), ".SchDoc", StringComparison.OrdinalIgnoreCase);
        }

        private void DispatchBridge(string jobPath, Point? canvasClickPoint)
        {
            EnsurePerUserBridgeHost();
            var bridgeProject = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LCSC2AD", "bridge", "LCSC2ADBridge.PrjScr");
            if (!File.Exists(bridgeProject))
            {
                bridgeProject = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "LCSC2AD", "bridge", "LCSC2ADBridge.PrjScr");
                if (!File.Exists(bridgeProject))
                {
                    throw new FileNotFoundException("LCSC2AD AD bridge project is missing.", bridgeProject);
                }
            }

            var runtimeClient = _client as RT_ClientServerInterface.IClient;
            var scriptingModule = runtimeClient?.GetServerModuleByName("ScriptingSystem");
            var launcher = scriptingModule?.GetCommandLauncher();
            if (launcher == null)
            {
                throw new InvalidOperationException(
                    $"AD ScriptingSystem is unavailable (runtime-client={runtimeClient != null}, " +
                    $"runtime-module={scriptingModule != null}).");
            }

            var designItemId = ReadBridgeDesignItemId(jobPath);
            if (!canvasClickPoint.HasValue)
            {
                // Manual toolbar dispatch may need to recover the host focus.
                // Automatic dispatch follows a real click in the active SchDoc,
                // so focusing that same view again can disturb its live zoom.
                ActivateHostWindow();
                FocusActiveSchematicView();
            }
            if (canvasClickPoint.HasValue &&
                TryGetSchematicLocation(canvasClickPoint.Value, out var cursorX, out var cursorY))
            {
                WritePlacementCursor(jobPath, cursorX, cursorY);
                WriteDiagnostic($"placement cursor anchored at schematic {cursorX},{cursorY}");
            }
            WriteDiagnostic($"dispatching placement job {Path.GetFileName(jobPath)}");
            const int parameterCapacity = 4096;
            var command = new StringBuilder("RunScript", parameterCapacity);
            var parameters = new StringBuilder(
                $"ProjectName={bridgeProject}|ProcName=LCSC2ADBridge.pas>AutoPlacePendingComponents",
                parameterCapacity);
            launcher.LaunchCommand(command, parameters, parameterCapacity, runtimeClient.GetCurrentView());
            WriteDiagnostic($"bridge script returned for placement job {Path.GetFileName(jobPath)}");
            WriteDiagnostic($"direct schematic placement command completed; job={Path.GetFileName(jobPath)}; " +
                $"component={designItemId}");
        }

        private static void EnsurePerUserBridgeHost()
        {
            var commonBridgeDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "LCSC2AD", "bridge");
            var userBridgeDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LCSC2AD", "bridge");
            var commonHost = Path.Combine(commonBridgeDirectory, "Lcsc2Ad.BridgeHost.exe");
            var userHost = Path.Combine(userBridgeDirectory, "Lcsc2Ad.BridgeHost.exe");
            if (!File.Exists(commonHost) || IsUserBridgeCurrent(commonHost, userHost))
            {
                return;
            }

            Directory.CreateDirectory(userBridgeDirectory);
            foreach (var sourceFile in Directory.EnumerateFiles(
                         commonBridgeDirectory,
                         "*",
                         SearchOption.TopDirectoryOnly))
            {
                File.Copy(
                    sourceFile,
                    Path.Combine(userBridgeDirectory, Path.GetFileName(sourceFile)),
                    true);
            }
        }

        private static bool IsUserBridgeCurrent(string commonHost, string userHost)
        {
            if (FilesMatch(commonHost, userHost))
            {
                return true;
            }

            return File.Exists(userHost) &&
                   File.GetLastWriteTimeUtc(userHost) > File.GetLastWriteTimeUtc(commonHost);
        }

        private static bool FilesMatch(string firstPath, string secondPath)
        {
            if (!File.Exists(firstPath) || !File.Exists(secondPath))
            {
                return false;
            }

            var first = new FileInfo(firstPath);
            var second = new FileInfo(secondPath);
            return first.Length == second.Length && first.LastWriteTimeUtc == second.LastWriteTimeUtc;
        }

        private void FocusActiveSchematicView()
        {
            var view = _client.GetCurrentView();
            var document = view?.Internal_GetOwnerDocument() as IServerDocument;
            if (!IsSchematicDocument(document))
            {
                throw new InvalidOperationException("The placement target lost its schematic view before dispatch.");
            }

            view.SetFocus();
            WriteDiagnostic($"focused schematic view {Path.GetFileName(document.GetFileName())}");
        }

        private bool TryGetSchematicLocation(Point canvasPoint, out int x, out int y)
        {
            x = 0;
            y = 0;
            var view = _client.GetCurrentView() as SCH.ISCH_GraphicalViewZoomableInterface;
            if (view == null)
            {
                WriteDiagnostic("could not convert placement cursor: current view is not schematic graphical view");
                return false;
            }

            view.ClientToSCHLocation(canvasPoint.X, canvasPoint.Y, out x, out y);
            return true;
        }

        private static void WritePlacementCursor(string jobPath, int x, int y)
        {
            var cursorDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LCSC2AD",
                "placement-cursor");
            Directory.CreateDirectory(cursorDirectory);
            var targetPath = Path.Combine(
                cursorDirectory,
                Path.GetFileName(jobPath) + ".tsv");
            var temporaryPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporaryPath, $"{x}\t{y}", Encoding.Unicode);
                if (File.Exists(targetPath))
                {
                    File.Replace(temporaryPath, targetPath, null);
                }
                else
                {
                    File.Move(temporaryPath, targetPath);
                }
            }
            finally
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
        }

        private static void ActivateHostWindow()
        {
            var handle = Process.GetCurrentProcess().MainWindowHandle;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            // Showing a maximized AD window with SW_SHOWNORMAL exits its
            // maximized/full-screen layout. Restore only a minimized window;
            // SetForegroundWindow is sufficient for every visible state.
            if (IsIconic(handle))
            {
                ShowWindow(handle, ShowWindowRestore);
            }
            SetForegroundWindow(handle);
        }

        private const int ShowWindowRestore = 9;

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        private static extern bool ScreenToClient(IntPtr hWnd, ref Point point);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out Rect rect);

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(Point point);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int virtualKey);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out Point point);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc callback, IntPtr module, uint threadId);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string moduleName);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);

        private delegate IntPtr LowLevelMouseProc(int code, IntPtr message, IntPtr data);

        [StructLayout(LayoutKind.Sequential)]
        private struct Point
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MsllHookStruct
        {
            public Point Point;
            public uint MouseData;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        private static string ReadBridgeDesignItemId(string jobPath)
        {
            var bridgePath = Path.Combine(jobPath, "altium-bridge.tsv");
            if (!File.Exists(bridgePath))
            {
                throw new FileNotFoundException("Placement bridge metadata is missing.", bridgePath);
            }

            foreach (var line in File.ReadLines(bridgePath, Encoding.UTF8))
            {
                var fields = line.Split('\t');
                if (fields.Length >= 3 && string.Equals(fields[0], "TARGET", StringComparison.Ordinal))
                {
                    var designItemId = UnescapeBridgeField(fields[2]);
                    if (!string.IsNullOrWhiteSpace(designItemId))
                    {
                        return designItemId;
                    }
                }
            }

            throw new InvalidDataException("Placement bridge metadata has no TARGET design item id.");
        }

        private static string UnescapeBridgeField(string value)
        {
            var builder = new StringBuilder(value.Length);
            for (var index = 0; index < value.Length; index++)
            {
                var character = value[index];
                if (character != '\\' || index == value.Length - 1)
                {
                    builder.Append(character);
                    continue;
                }

                character = value[++index];
                if (character == 'u' && index + 4 < value.Length &&
                    ushort.TryParse(value.Substring(index + 1, 4), NumberStyles.AllowHexSpecifier,
                        CultureInfo.InvariantCulture, out var codeUnit))
                {
                    builder.Append((char)codeUnit);
                    index += 4;
                    continue;
                }

                builder.Append(character == 't' ? '\t' : character == 'r' ? '\r' : character == 'n' ? '\n' : character);
            }

            return builder.ToString();
        }

        internal static void WriteDiagnostic(string message)
        {
            try
            {
                var directory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "LCSC2AD", "logs");
                Directory.CreateDirectory(directory);
                File.AppendAllText(
                    Path.Combine(directory, "ad-placement-extension.log"),
                    $"{DateTime.UtcNow:O}\t{message}{Environment.NewLine}");
            }
            catch
            {
                // Diagnostics must never prevent AD from constructing the server.
            }
        }
    }

}

namespace CSharpPlugin
{

    /// <summary>
    /// AD discovers managed server extensions through this conventional COM-facing
    /// factory.  The exact type name is part of AD's loader contract.
    /// </summary>
    public interface IPluginFactory
    {
        object InvokePluginFactory(IClient client);
    }

    [ClassInterface(ClassInterfaceType.None)]
    public class PluginFactory : IPluginFactory
    {
        private static readonly object InstanceSync = new object();
        private static PluginServerModule _instance;

        public object InvokePluginFactory(IClient client)
        {
            PluginServerModule.WriteDiagnostic("plugin factory invoked");
            try
            {
                lock (InstanceSync)
                {
                    // AD can invoke the managed factory again while the same X2
                    // process is still running. Keeping and returning the original
                    // module prevents its ApplicationIdle callback from being
                    // garbage-collected and avoids re-snapshotting a live request
                    // as a pre-existing job.
                    if (_instance != null)
                    {
                        PluginServerModule.WriteDiagnostic("plugin factory reused resident instance");
                        return _instance;
                    }

                    _instance = new PluginServerModule(client, "LCSC2ADPlacement");
                    return _instance;
                }
            }
            catch (Exception exception)
            {
                PluginServerModule.WriteDiagnostic(
                    $"plugin factory failure: {exception.GetType().FullName}: {exception.Message}");
                throw;
            }
        }
    }

}
