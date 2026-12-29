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
        private static readonly TimeSpan SchematicDoubleClickLifetime = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan DuplicateDoubleClickDebounce = TimeSpan.FromMilliseconds(100);
        private static readonly TimeSpan FailedDispatchRetryPeriod = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(2);
        private const int WhKeyboardLl = 13;
        private const int WhMouseLl = 14;
        private const int WmLButtonDown = 0x0201;
        private const int WmLButtonDblClk = 0x0203;
        private const int WmKeyDown = 0x0100;
        private const int WmSysKeyDown = 0x0104;
        private const int WmNcDestroy = 0x0082;
        private const int VkEscape = 0x1B;
        private const int GwlpWndProc = -4;
        private const uint GaRoot = 2;
        private const uint LlmhfInjected = 0x00000001;
        private const uint LlmhfLowerIlInjected = 0x00000002;
        private const int SmCxDoubleClk = 36;
        private const int SmCyDoubleClk = 37;
        // SchView is the native graphical canvas used by both AD22 and AD26.
        // Document tabs are separate TGUIDocBarButton windows, so only this
        // exact child window may confirm an automatic placement request.
        private const string SchematicCanvasWindowClass = "SchView";
        private const int MaxParentTraversal = 32;
        private static readonly LowLevelMouseProc MouseHookCallback = OnMouseHook;
        private static readonly LowLevelKeyboardProc KeyboardHookCallback = OnKeyboardHook;
        private static readonly WindowProc SchematicCanvasWindowProc = OnSchematicCanvasWindowProc;
        private static readonly object KeyboardHookSync = new object();
        private static IntPtr _mouseHook;
        private static IntPtr _keyboardHook;
        private static System.Threading.Thread _keyboardHookThread;
        private static IntPtr _subclassedCanvasWindow;
        private static Action<Point> _followMouse;
        private const int WmMouseMove = 0x0200;

        // ChooseLocationInteractively can consume WM_MOUSEMOVE inside its modal
        // loop before SchView receives it. Sample on that same UI thread, via
        // a private message-only window, never on the keyboard/worker thread.
        private sealed class HoverSampler : System.Windows.Forms.NativeWindow, IDisposable
        {
            private const int WmTimer = 0x0113;
            private static readonly UIntPtr TimerId = new UIntPtr(1);
            private readonly IntPtr _canvas;
            public int Samples { get; private set; }
            public int Hits { get; private set; }

            public HoverSampler(IntPtr canvas)
            {
                _canvas = canvas;
                CreateHandle(new System.Windows.Forms.CreateParams { Parent = new IntPtr(-3) });
                if (SetTimer(Handle, TimerId, 16, IntPtr.Zero) == UIntPtr.Zero)
                {
                    DestroyHandle();
                    throw new InvalidOperationException("Could not start compact hover sampling");
                }
            }

            protected override void WndProc(ref System.Windows.Forms.Message message)
            {
                if (message.Msg != WmTimer || message.WParam.ToInt64() != 1)
                {
                    base.WndProc(ref message);
                    return;
                }
                try
                {
                    Samples++;
                    var follow = _followMouse;
                    if (follow == null || _canvas != _subclassedCanvasWindow ||
                        !IsCurrentApplicationForeground() || !TryGetLiveCanvasPoint(out var point)) return;
                    Hits++;
                    follow(point);
                }
                catch (Exception error)
                {
                    _followMouse = null;
                    WriteDiagnostic("compact hover stopped: " + error.Message);
                }
            }

            public void Dispose()
            {
                if (Handle == IntPtr.Zero) return;
                KillTimer(Handle, TimerId);
                DestroyHandle();
            }

            [DllImport("user32.dll")]
            private static extern UIntPtr SetTimer(IntPtr window, UIntPtr id, uint interval, IntPtr callback);

            [DllImport("user32.dll")]
            private static extern bool KillTimer(IntPtr window, UIntPtr id);
        }
        private static IntPtr _originalCanvasWindowProc;
        private static long _lastSchematicClickUtcTicks;
        private static int _lastSchematicClickCanvasX;
        private static int _lastSchematicClickCanvasY;
        private static long _doubleClickCandidateUtcTicks;
        private static int _doubleClickCandidateCanvasX;
        private static int _doubleClickCandidateCanvasY;
        private static long _doubleClickCandidateCanvasWindow;
        private static long _lastRecordedDoubleClickUtcTicks;
        private static int _lastRecordedDoubleClickCanvasX;
        private static int _lastRecordedDoubleClickCanvasY;
        private static long _lastRecordedDoubleClickCanvasWindow;
        private static int _hostProcessId;
        private static string _activePlacementJob;
        private static DateTime _nextHeartbeatUtc = DateTime.MinValue;
        private readonly IClient _client;
        private bool _dispatchInProgress;
        private DateTime _nextScanUtc = DateTime.MinValue;
        private string _lastDispatchedJob;
        private DateTime _lastDispatchUtc = DateTime.MinValue;
        private bool _lastDispatchFailed;
        private string _armedPlacementJob;
        private bool _compactPlacement;
        private CompactPickup _pickup;
        private static string _waitingCompactJob;
        private static string _cancelCompactJob;
        private DateTime _armedPlacementNotBeforeUtc = DateTime.MinValue;

        public PluginServerModule(IClient client, string moduleName)
            : base(client, moduleName)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _hostProcessId = Process.GetCurrentProcess().Id;
            WriteDiagnostic("extension loaded");
            WriteDiagnostic($"placement extension constructed; thread={System.Threading.Thread.CurrentThread.ManagedThreadId}; deferring click hook to AD UI idle");
        }

        protected override IServerDocument NewDocumentInstance(string argKind, string argFileName) => null;

        protected override void ApplicationIdleImpl()
        {
            PublishHeartbeat();
            // AD26 can construct automatically loaded extension servers on a
            // short-lived factory thread. WH_MOUSE_LL callbacks are delivered
            // through the message queue of the thread that installed the hook,
            // so a hook created in the constructor can have a valid handle yet
            // never receive a click. ApplicationIdleImpl runs on AD's persistent
            // UI/message thread; install (or retry) the hook here instead.
            // On some AD26 builds a WH_MOUSE_LL hook can be installed successfully
            // yet AD's graphical view does not deliver its clicks through that
            // callback.  SchView itself is the authoritative canvas window, so
            // subclass it on AD's UI thread and receive its native mouse messages
            // directly.  The low-level hook remains a compatibility fallback for
            // older AD builds where the child window is recreated differently.
            EnsureSchematicCanvasSubclass();
            InstallMouseHook();
            InstallKeyboardHook();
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

                if (_compactPlacement && (pendingJob == System.Threading.Volatile.Read(ref _cancelCompactJob) ||
                    DateTime.UtcNow - _armedPlacementNotBeforeUtc > TimeSpan.FromSeconds(45)))
                {
                    var failed = Path.Combine(Directory.GetParent(pendingJob).Parent.FullName, "failed");
                    Directory.CreateDirectory(failed);
                    Directory.Move(pendingJob, Path.Combine(failed, Path.GetFileName(pendingJob)));
                    System.Threading.Interlocked.Exchange(ref _waitingCompactJob, null);
                    WritePlacementState(pendingJob, "CANCELLED");
                    WriteDiagnostic("compact placement cancelled before dispatch");
                    return;
                }

                if (!IsAutomaticPlacementReady())
                {
                    return;
                }

                Point canvasClickPoint;
                if (_compactPlacement)
                {
                    // The double-click in CRDITO is the gesture. Wait for the
                    // physical pointer to enter this AD instance's actual canvas.
                    if (!TryGetLiveCanvasPoint(out canvasClickPoint))
                        return;
                    System.Threading.Interlocked.Exchange(ref _waitingCompactJob, null);
                }
                else if (!TryConsumeRecentSchematicClick(
                        _armedPlacementNotBeforeUtc, out canvasClickPoint))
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
            ((CommandLauncher)CommandLauncher).RegisterCommand("RefreshPlacementCursor", RefreshPlacementCursor);
            ((CommandLauncher)CommandLauncher).RegisterCommand("FollowPlacementCursor", FollowPlacementCursor);
        }

        private static string FollowFile(string job, string extension) => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LCSC2AD", "placement-cursor", Path.GetFileName(job) + extension);

        private static SCH.ISch_Component FindNewComponent(SCH.ISch_Document sheet, string uid)
        {
            if (string.IsNullOrWhiteSpace(uid)) return null;
            var raw = sheet.Internal_SchIterator_Create();
            try
            {
                var iterator = (SCH.ISch_Iterator)raw;
                SCH.ISch_Component match = null;
                for (var item = iterator.Internal_FirstSchObject(); item != null; item = iterator.Internal_NextSchObject())
                {
                    if (!(item is SCH.ISch_Component part) || part.GetState_UniqueId() != uid ||
                        !part.GetState_Selection()) continue;
                    if (match != null) return null;
                    match = part;
                }
                return match;
            }
            finally { sheet.SchIterator_Destroy(ref raw); }
        }

        // Move Selection is a two-point edit. For a new compact part, the
        // reference is already known. Ask AD only for the final snapped point.
        private void FollowPlacementCursor(IServerDocumentView context, ref string parameters)
        {
            var job = _activePlacementJob;
            if (!_compactPlacement || job == null || job != _armedPlacementJob) return;
            try
            {
                var request = FollowFile(job, ".follow");
                var uid = File.ReadAllText(request).Trim();
                File.Delete(request);
                if (!IsAutomaticPlacementReady()) return;
                var view = _client.GetCurrentView();
                var sheet = SCH.GlobalVars.SchServer?.Internal_GetCurrentSchDocument() as SCH.ISch_Document;
                if (sheet == null) throw new InvalidOperationException("No active SchDoc");
                var part = FindNewComponent(sheet, uid);
                if (part == null) throw new InvalidOperationException("New component not uniquely selected");
                var graphical = view as SCH.ISCH_GraphicalViewZoomableInterface;
                if (graphical == null) throw new InvalidOperationException("No schematic graphical view");
                view.SetFocus();
                var snap = sheet.GetState_SnapGridOn();
                int lastX = int.MinValue, lastY = int.MinValue, moves = 0;
                if (_subclassedCanvasWindow == IntPtr.Zero)
                    throw new InvalidOperationException("SchView is not attached");
                var canvas = _subclassedCanvasWindow;
                var updating = false;
                _followMouse = point =>
                {
                    if (updating || !IsCurrentApplicationForeground()) return;
                    updating = true;
                    try
                    {
                        graphical.ClientToSCHLocation(point.X, point.Y, out var x, out var y);
                        if (snap) { x = sheet.GridCoordinateClosest(x); y = sheet.GridCoordinateClosest(y); }
                        if (x == lastX && y == lastY) return;
                        part.GraphicallyInvalidate();
                        part.MoveToXY(x, y);
                        part.GraphicallyInvalidate();
                        UpdateWindow(canvas);
                        lastX = x;
                        lastY = y;
                        moves++;
                    }
                    catch (Exception error)
                    {
                        _followMouse = null;
                        WriteDiagnostic("compact preview stopped: " + error.Message);
                    }
                    finally { updating = false; }
                };
                DXP.IPoint location = new DXP.Point();
                bool confirmed;
                try
                {
                    using (var hover = new HoverSampler(canvas))
                    {
                        if (TryGetLiveCanvasPoint(out var start)) _followMouse(start);
                        WriteDiagnostic("compact follow started: hover sampling active");
                        confirmed = sheet.ChooseLocationInteractively(ref location, "Click to place component; Esc to cancel");
                        WriteDiagnostic($"compact hover: samples={hover.Samples}; canvas={hover.Hits}");
                    }
                }
                finally { _followMouse = null; }
                WriteDiagnostic($"compact follow: moves={moves}; confirmed={confirmed}");
                if (confirmed && location != null)
                {
                    _pickup?.Update(location.GetX(), location.GetY());
                    WritePlacementCursor(job, location.GetX(), location.GetY());
                }
                else
                    File.WriteAllText(FollowFile(job, ".cancelled"), "CANCELLED");
            }
            catch (Exception error)
            {
                WriteDiagnostic($"compact follow failed: {error.GetType().Name}: {error.Message}");
            }
        }

        private static bool TryGetLiveCanvasPoint(out Point point)
        {
            point = default;
            return GetCursorPos(out var screen) && TryGetSchematicCanvasPoint(screen, out point, out var canvas)
                && (_subclassedCanvasWindow == IntPtr.Zero || canvas == _subclassedCanvasWindow);
        }

        // Run on the AD UI thread, after merge and cache refresh. The cursor
        // may have travelled across the sheet since the first pointer event.
        private void RefreshPlacementCursor(IServerDocumentView context, ref string parameters)
        {
            try
            {
                var job = _activePlacementJob;
                if (!_compactPlacement || job == null || job != _armedPlacementJob) return;
                if (File.Exists(GetPlacementCancellationPath(job)) || !IsAutomaticPlacementReady())
                {
                    WriteDiagnostic("compact pickup stopped: Esc or inactive SchDoc");
                    return;
                }
                var document = _client.GetCurrentView()?.Internal_GetOwnerDocument() as IServerDocument;
                var pickup = _pickup;
                if (pickup != null && !pickup.Matches(job, document?.GetFileName(), _subclassedCanvasWindow))
                {
                    WriteDiagnostic("compact pickup stopped: sheet or canvas changed");
                    return;
                }
                if (TryGetLiveCanvasPoint(out var point) && TryGetSchematicLocation(point, out var x, out var y))
                {
                    pickup?.Update(x, y);
                    WritePlacementCursor(job, x, y, true);
                    WriteDiagnostic($"compact cursor refreshed at {x},{y}");
                }
                else if (pickup != null)
                {
                    // Reloading the libraries can temporarily cover SchView. The
                    // hover sampler resumes live tracking as soon as it is visible.
                    WritePlacementCursor(job, pickup.X, pickup.Y, true);
                    WriteDiagnostic("compact pickup retained: transient canvas miss; waiting for confirmation");
                }
            }
            catch (Exception error)
            {
                WriteDiagnostic("compact cursor unavailable: " + error.Message);
            }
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

            var placement = false;
            foreach (var line in File.ReadLines(bridgePath))
            {
                if (line.StartsWith("COMPACT_CANVAS\t", StringComparison.Ordinal))
                    return placement && line == "COMPACT_CANVAS\t" + _hostProcessId.ToString(CultureInfo.InvariantCulture);
                if (line.StartsWith("ACTION\t", StringComparison.Ordinal)) placement = line == "ACTION\tPLACE_SCHEMATIC";
                if (line.StartsWith("PIN\t", StringComparison.Ordinal)) break;
            }
            return placement;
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

        private string _projectPath = "";

        private void PublishHeartbeat()
        {
            var now = DateTime.UtcNow;
            if (now < _nextHeartbeatUtc)
            {
                return;
            }

            _nextHeartbeatUtc = now + HeartbeatInterval;
            // Only sample on the idle heartbeat, never during library replacement
            // or while the script project temporarily owns the workspace.
            if (!_dispatchInProgress && _followMouse == null &&
                now - _lastDispatchUtc > HeartbeatInterval)
            {
                try
                {
                    if (_client.IsQuitting()) return;
                    var project = DXP.GlobalVars.DXPWorkSpace?.DM_FocusedProject();
                    var path = project?.DM_ProjectFullPath();
                    _projectPath = !string.IsNullOrWhiteSpace(path) &&
                        string.Equals(Path.GetExtension(path), ".PrjPcb", StringComparison.OrdinalIgnoreCase)
                        ? path : "";
                }
                catch { _projectPath = ""; }
            }
            try
            {
                var directory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "LCSC2AD", "bridge");
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, "placement-extension.ready");
                File.WriteAllText(
                    path,
                    "PID\t" + _hostProcessId.ToString(CultureInfo.InvariantCulture) + Environment.NewLine +
                    "COMPACT_CANVAS\t1" + Environment.NewLine +
                    "PROJECT\t" + _projectPath + Environment.NewLine +
                    "HEARTBEAT_UTC\t" + now.ToString("O", CultureInfo.InvariantCulture) + Environment.NewLine,
                    Encoding.UTF8);
            }
            catch
            {
                // The desktop application reports the missing heartbeat before
                // it creates a task; AD itself must never fail because diagnostics
                // cannot be written.
            }
        }

        private void ArmPlacementJob(string jobPath)
        {
            if (string.Equals(jobPath, _armedPlacementJob, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var bridgePath = Path.Combine(jobPath, "altium-bridge.tsv");
            _compactPlacement = File.ReadLines(bridgePath).Take(10).Any(line =>
                line == "COMPACT_CANVAS\t" + _hostProcessId.ToString(CultureInfo.InvariantCulture));
            System.Threading.Interlocked.Exchange(ref _waitingCompactJob, _compactPlacement ? jobPath : null);
            _armedPlacementJob = jobPath;
            _armedPlacementNotBeforeUtc = File.GetLastWriteTimeUtc(bridgePath);
            System.Threading.Interlocked.Exchange(ref _doubleClickCandidateUtcTicks, 0);
            if (_compactPlacement) WriteDiagnostic("compact placement armed; waiting for SchDoc pointer");
            else WriteDiagnostic($"placement job armed; waiting for a SchDoc canvas double-click after {_armedPlacementNotBeforeUtc:O}; job={Path.GetFileName(jobPath)}");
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

            WriteDiagnostic($"schematic click hook installed; module=0x{moduleHandle.ToInt64():X}; hook=0x{_mouseHook.ToInt64():X}; thread={System.Threading.Thread.CurrentThread.ManagedThreadId}");
            WriteDiagnostic("placement idle polling started; waiting for a SchDoc canvas double-click");
        }

        private static void InstallKeyboardHook()
        {
            lock (KeyboardHookSync)
            {
                if (_keyboardHookThread?.IsAlive == true)
                {
                    return;
                }

                _keyboardHookThread = new System.Threading.Thread(RunKeyboardHookMessageLoop)
                {
                    IsBackground = true,
                    Name = "LCSC2AD Esc cancellation hook"
                };
                _keyboardHookThread.Start();
            }
        }

        private static void RunKeyboardHookMessageLoop()
        {
            var moduleHandle = GetModuleHandle(null);
            var hook = SetWindowsHookExKeyboard(WhKeyboardLl, KeyboardHookCallback, moduleHandle, 0);
            if (hook == IntPtr.Zero)
            {
                WriteDiagnostic($"could not install Esc cancellation hook; win32={Marshal.GetLastWin32Error()}");
                return;
            }

            _keyboardHook = hook;
            WriteDiagnostic($"Esc cancellation hook installed; module=0x{moduleHandle.ToInt64():X}; hook=0x{hook.ToInt64():X}");
            try
            {
                NativeMessage message;
                while (GetMessage(out message, IntPtr.Zero, 0, 0) > 0)
                {
                    // GetMessage dispatches WH_KEYBOARD_LL callbacks on this
                    // dedicated thread while AD's UI thread runs its native move.
                }
            }
            finally
            {
                UnhookWindowsHookEx(hook);
                if (_keyboardHook == hook)
                {
                    _keyboardHook = IntPtr.Zero;
                }
            }
        }

        private static void EnsureSchematicCanvasSubclass()
        {
            var canvasWindow = FindVisibleSchematicCanvasWindow();
            if (canvasWindow == _subclassedCanvasWindow)
            {
                return;
            }

            RestoreSchematicCanvasWindowProc();
            if (canvasWindow == IntPtr.Zero)
            {
                return;
            }

            var originalWindowProc = SetWindowProcedure(canvasWindow, SchematicCanvasWindowProc);
            if (originalWindowProc == IntPtr.Zero)
            {
                WriteDiagnostic($"could not subclass SchView canvas; win32={Marshal.GetLastWin32Error()}");
                return;
            }

            _subclassedCanvasWindow = canvasWindow;
            _originalCanvasWindowProc = originalWindowProc;
            WriteDiagnostic($"SchView canvas message listener attached; window=0x{canvasWindow.ToInt64():X}; thread={System.Threading.Thread.CurrentThread.ManagedThreadId}");
        }

        private static void RestoreSchematicCanvasWindowProc()
        {
            var canvasWindow = _subclassedCanvasWindow;
            var originalWindowProc = _originalCanvasWindowProc;
            _subclassedCanvasWindow = IntPtr.Zero;
            _originalCanvasWindowProc = IntPtr.Zero;
            if (canvasWindow == IntPtr.Zero || originalWindowProc == IntPtr.Zero || !IsWindow(canvasWindow))
            {
                return;
            }

            SetWindowProcedure(canvasWindow, originalWindowProc);
            WriteDiagnostic($"SchView canvas message listener detached; window=0x{canvasWindow.ToInt64():X}");
        }

        private static IntPtr FindVisibleSchematicCanvasWindow()
        {
            // AD26 also has an invisible TApplication helper that can be
            // returned as MainWindowHandle instead of the document frame.
            var hostWindow = IsCurrentApplicationForeground() ? GetForegroundWindow() :
                Process.GetCurrentProcess().MainWindowHandle;
            if (hostWindow == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            var candidate = IntPtr.Zero;
            var candidateArea = 0L;
            EnumChildWindows(hostWindow, (window, _) =>
            {
                if (!IsWindowVisible(window) || !string.Equals(
                        GetWindowClassName(window),
                        SchematicCanvasWindowClass,
                        StringComparison.OrdinalIgnoreCase) ||
                    !GetWindowRect(window, out var bounds))
                {
                    return true;
                }

                var width = Math.Max(0, bounds.Right - bounds.Left);
                var height = Math.Max(0, bounds.Bottom - bounds.Top);
                var area = (long)width * height;
                if (area > candidateArea)
                {
                    candidate = window;
                    candidateArea = area;
                }

                return true;
            }, IntPtr.Zero);
            return candidate;
        }

        private static IntPtr OnSchematicCanvasWindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
        {
            var originalWindowProc = _originalCanvasWindowProc;
            try
            {
                if (message == WmMouseMove && window == _subclassedCanvasWindow &&
                    _followMouse != null && TryGetLiveCanvasPoint(out var cursor))
                    _followMouse(cursor);

                if ((message == WmLButtonDown || message == WmLButtonDblClk) &&
                    window == _subclassedCanvasWindow)
                {
                    var canvasPoint = new Point
                    {
                        X = GetSignedLowWord(lParam),
                        Y = GetSignedHighWord(lParam)
                    };
                    if (TryRegisterSchematicCanvasDoubleClick(
                            window,
                            canvasPoint,
                            message == WmLButtonDblClk))
                    {
                        CaptureSchematicCanvasDoubleClick(window, canvasPoint);
                    }
                }

                if (message == WmKeyDown && wParam.ToInt64() == VkEscape &&
                    window == _subclassedCanvasWindow)
                {
                    RecordPlacementCancellation();
                }

                if (message == WmNcDestroy && window == _subclassedCanvasWindow)
                {
                    _subclassedCanvasWindow = IntPtr.Zero;
                    _originalCanvasWindowProc = IntPtr.Zero;
                    WriteDiagnostic("SchView canvas was recreated; message listener will reattach on idle");
                }
            }
            catch (Exception exception)
            {
                // A native window procedure must never allow managed exceptions
                // to cross the AD message boundary.
                WriteDiagnostic($"SchView message listener failure: {exception.GetType().Name}: {exception.Message}");
            }

            return originalWindowProc != IntPtr.Zero
                ? CallWindowProc(originalWindowProc, window, message, wParam, lParam)
                : IntPtr.Zero;
        }

        private static int GetSignedLowWord(IntPtr value) => unchecked((short)(value.ToInt64() & 0xFFFF));

        private static int GetSignedHighWord(IntPtr value) => unchecked((short)((value.ToInt64() >> 16) & 0xFFFF));

        private static IntPtr SetWindowProcedure(IntPtr window, WindowProc procedure) =>
            SetWindowLongPtr(window, GwlpWndProc, Marshal.GetFunctionPointerForDelegate(procedure));

        private static IntPtr SetWindowProcedure(IntPtr window, IntPtr procedure) =>
            SetWindowLongPtr(window, GwlpWndProc, procedure);

        private static IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value) =>
            IntPtr.Size == 8
                ? SetWindowLongPtr64(window, index, value)
                : new IntPtr(SetWindowLong32(window, index, value.ToInt32()));

        private static IntPtr OnMouseHook(int code, IntPtr message, IntPtr data)
        {
            var mouseMessage = message.ToInt64();
            if (code >= 0 && (mouseMessage == WmLButtonDown || mouseMessage == WmLButtonDblClk) &&
                TryGetPhysicalMouseClick(data, out var point) &&
                TryGetSchematicCanvasPoint(point, out var canvasPoint, out var canvasWindow) &&
                TryRegisterSchematicCanvasDoubleClick(
                    canvasWindow,
                    canvasPoint,
                    mouseMessage == WmLButtonDblClk))
            {
                CaptureSchematicCanvasDoubleClick(canvasWindow, canvasPoint);
            }

            return CallNextHookEx(_mouseHook, code, message, data);
        }

        private static IntPtr OnKeyboardHook(int code, IntPtr message, IntPtr data)
        {
            try
            {
                var keyboardMessage = message.ToInt64();
                if (code >= 0 &&
                    (keyboardMessage == WmKeyDown || keyboardMessage == WmSysKeyDown) &&
                    data != IntPtr.Zero &&
                    Marshal.PtrToStructure<KbdLlHookStruct>(data).VirtualKeyCode == VkEscape &&
                    IsCurrentApplicationForeground())
                {
                    RecordPlacementCancellation();
                }
            }
            catch (Exception exception)
            {
                WriteDiagnostic($"Esc cancellation hook failure: {exception.GetType().Name}: {exception.Message}");
            }

            return CallNextHookEx(_keyboardHook, code, message, data);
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

        private static bool TryGetSchematicCanvasPoint(
            Point screenPoint,
            out Point canvasPoint,
            out IntPtr canvasWindow)
        {
            canvasPoint = default;
            canvasWindow = IntPtr.Zero;
            var clickedWindow = WindowFromPoint(screenPoint);
            canvasWindow = FindSchematicCanvasWindow(clickedWindow);
            if (canvasWindow == IntPtr.Zero)
            {
                return false;
            }

            var hostWindow = GetAncestor(canvasWindow, GaRoot);
            var canvasClientPoint = screenPoint;
            GetWindowThreadProcessId(hostWindow, out var hostProcessId);
            if (hostWindow == IntPtr.Zero || hostProcessId != (uint)_hostProcessId ||
                !ScreenToClient(canvasWindow, ref canvasClientPoint) ||
                !GetClientRect(canvasWindow, out var clientRect))
            {
                return false;
            }

            if (canvasClientPoint.X < clientRect.Left || canvasClientPoint.X >= clientRect.Right ||
                canvasClientPoint.Y < clientRect.Top || canvasClientPoint.Y >= clientRect.Bottom)
            {
                return false;
            }

            // The graphical-view API uses SchView client coordinates directly.
            canvasPoint = canvasClientPoint;
            return true;
        }

        private static bool TryRegisterSchematicCanvasDoubleClick(
            IntPtr canvasWindow,
            Point canvasPoint,
            bool isExplicitDoubleClickMessage)
        {
            var nowTicks = DateTime.UtcNow.Ticks;
            var windowHandle = canvasWindow.ToInt64();
            if (isExplicitDoubleClickMessage)
            {
                var lastRecordedTicks = System.Threading.Interlocked.CompareExchange(
                    ref _lastRecordedDoubleClickUtcTicks, 0, 0);
                if (lastRecordedTicks > 0 &&
                    new TimeSpan(nowTicks - lastRecordedTicks) <= DuplicateDoubleClickDebounce &&
                    System.Threading.Interlocked.CompareExchange(ref _lastRecordedDoubleClickCanvasWindow, 0, 0) == windowHandle &&
                    IsWithinDoubleClickArea(
                        canvasPoint,
                        System.Threading.Interlocked.CompareExchange(ref _lastRecordedDoubleClickCanvasX, 0, 0),
                        System.Threading.Interlocked.CompareExchange(ref _lastRecordedDoubleClickCanvasY, 0, 0)))
                {
                    return false;
                }

                return true;
            }

            var candidateTicks = System.Threading.Interlocked.Exchange(ref _doubleClickCandidateUtcTicks, nowTicks);
            var candidateWindow = System.Threading.Interlocked.Exchange(ref _doubleClickCandidateCanvasWindow, windowHandle);
            var candidateX = System.Threading.Interlocked.Exchange(ref _doubleClickCandidateCanvasX, canvasPoint.X);
            var candidateY = System.Threading.Interlocked.Exchange(ref _doubleClickCandidateCanvasY, canvasPoint.Y);
            return candidateTicks > 0 &&
                   new TimeSpan(nowTicks - candidateTicks) <= TimeSpan.FromMilliseconds(GetDoubleClickTime()) &&
                   candidateWindow == windowHandle &&
                   IsWithinDoubleClickArea(canvasPoint, candidateX, candidateY);
        }

        private static bool IsWithinDoubleClickArea(Point point, int x, int y)
        {
            var horizontalTolerance = Math.Max(1, GetSystemMetrics(SmCxDoubleClk) / 2);
            var verticalTolerance = Math.Max(1, GetSystemMetrics(SmCyDoubleClk) / 2);
            return Math.Abs(point.X - x) <= horizontalTolerance && Math.Abs(point.Y - y) <= verticalTolerance;
        }

        private static void CaptureSchematicCanvasDoubleClick(IntPtr canvasWindow, Point canvasPoint)
        {
            var nowTicks = DateTime.UtcNow.Ticks;
            System.Threading.Interlocked.Exchange(ref _lastRecordedDoubleClickCanvasWindow, canvasWindow.ToInt64());
            System.Threading.Interlocked.Exchange(ref _lastRecordedDoubleClickCanvasX, canvasPoint.X);
            System.Threading.Interlocked.Exchange(ref _lastRecordedDoubleClickCanvasY, canvasPoint.Y);
            System.Threading.Interlocked.Exchange(ref _lastRecordedDoubleClickUtcTicks, nowTicks);
            System.Threading.Interlocked.Exchange(ref _doubleClickCandidateUtcTicks, 0);
            System.Threading.Interlocked.Exchange(ref _lastSchematicClickCanvasX, canvasPoint.X);
            System.Threading.Interlocked.Exchange(ref _lastSchematicClickCanvasY, canvasPoint.Y);
            System.Threading.Interlocked.Exchange(ref _lastSchematicClickUtcTicks, nowTicks);
            WriteDiagnostic($"schematic canvas double-click captured; client={canvasPoint.X},{canvasPoint.Y}");
        }

        private static IntPtr FindSchematicCanvasWindow(IntPtr window)
        {
            for (var level = 0; window != IntPtr.Zero && level < MaxParentTraversal; level++)
            {
                if (string.Equals(GetWindowClassName(window), SchematicCanvasWindowClass,
                    StringComparison.OrdinalIgnoreCase))
                {
                    return window;
                }

                window = GetParent(window);
            }

            return IntPtr.Zero;
        }

        private static string GetWindowClassName(IntPtr window)
        {
            var buffer = new StringBuilder(256);
            return GetClassName(window, buffer, buffer.Capacity) > 0 ? buffer.ToString() : string.Empty;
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
            if (clickedAtUtc < notBeforeUtc || DateTime.UtcNow - clickedAtUtc > SchematicDoubleClickLifetime)
            {
                return false;
            }

            canvasPoint = new Point
            {
                X = System.Threading.Interlocked.CompareExchange(ref _lastSchematicClickCanvasX, 0, 0),
                Y = System.Threading.Interlocked.CompareExchange(ref _lastSchematicClickCanvasY, 0, 0)
            };
            WriteDiagnostic($"schematic canvas double-click consumed; client={canvasPoint.X},{canvasPoint.Y}; clicked={clickedAtUtc:O}");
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
            _pickup = null;
            if (canvasClickPoint.HasValue &&
                TryGetSchematicLocation(canvasClickPoint.Value, out var cursorX, out var cursorY))
            {
                if (_compactPlacement && _subclassedCanvasWindow != IntPtr.Zero)
                {
                    var sheet = _client.GetCurrentView()?.Internal_GetOwnerDocument() as IServerDocument;
                    var file = sheet?.GetFileName();
                    if (!string.IsNullOrWhiteSpace(file))
                        _pickup = new CompactPickup(jobPath, file, _subclassedCanvasWindow, cursorX, cursorY);
                }
                WritePlacementCursor(jobPath, cursorX, cursorY);
                WriteDiagnostic($"placement cursor anchored at schematic {cursorX},{cursorY}");
            }
            WriteDiagnostic($"dispatching placement job {Path.GetFileName(jobPath)}");
            const int parameterCapacity = 4096;
            var command = new StringBuilder("RunScript", parameterCapacity);
            var parameters = new StringBuilder(
                $"ProjectName={bridgeProject}|ProcName=LCSC2ADBridge.pas>AutoPlacePendingComponents",
                parameterCapacity);
            ArmPlacementCancellation(jobPath);
            // LaunchCommand queues the DelphiScript command and returns before
            // Sch:MoveSelectedObjects has completed.  Keep this job armed until
            // the next placement replaces it so Esc can cancel the live object.
            launcher.LaunchCommand(command, parameters, parameterCapacity, runtimeClient.GetCurrentView());
            WriteDiagnostic($"bridge script queued for placement job {Path.GetFileName(jobPath)}");
            WriteDiagnostic($"direct schematic placement command queued; job={Path.GetFileName(jobPath)}; " +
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

        private static void WritePlacementCursor(string jobPath, int x, int y, bool supportsFollow = false)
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
                File.WriteAllText(temporaryPath, $"{x}\t{y}" + (supportsFollow ? "\tFOLLOW" : ""), Encoding.Unicode);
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

        private static void ArmPlacementCancellation(string jobPath)
        {
            _activePlacementJob = jobPath;
            var cancellationPath = GetPlacementCancellationPath(jobPath);
            try
            {
                if (File.Exists(cancellationPath))
                {
                    File.Delete(cancellationPath);
                }
            }
            catch (Exception exception)
            {
                WriteDiagnostic($"could not clear stale placement cancellation: {exception.GetType().Name}: {exception.Message}");
            }
        }

        private static void RecordPlacementCancellation()
        {
            var waiting = System.Threading.Volatile.Read(ref _waitingCompactJob);
            if (waiting != null && Directory.Exists(waiting))
            {
                System.Threading.Interlocked.Exchange(ref _cancelCompactJob, waiting);
                return;
            }
            var jobPath = _activePlacementJob;
            if (string.IsNullOrWhiteSpace(jobPath))
            {
                return;
            }

            try
            {
                var cancellationPath = GetPlacementCancellationPath(jobPath);
                Directory.CreateDirectory(Path.GetDirectoryName(cancellationPath));
                File.WriteAllText(cancellationPath, "ESC\t" + DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), Encoding.UTF8);
                // The bridge script can be queued behind AD's message loop.  Publish
                // the terminal state immediately so the desktop UI is not dependent
                // on the script starting (or on the native move command unwinding).
                WritePlacementState(jobPath, "CANCELLED");
                WriteDiagnostic($"placement cancellation requested; job={Path.GetFileName(jobPath)}");
            }
            catch (Exception exception)
            {
                WriteDiagnostic($"could not record placement cancellation: {exception.GetType().Name}: {exception.Message}");
            }
        }

        private static void WritePlacementState(string jobPath, string state)
        {
            var stateDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LCSC2AD",
                "placement-state");
            Directory.CreateDirectory(stateDirectory);
            var statePath = Path.Combine(stateDirectory, Path.GetFileName(jobPath) + ".tsv");
            var temporaryPath = statePath + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(
                    temporaryPath,
                    state + "\t" + DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                if (File.Exists(statePath))
                {
                    File.Replace(temporaryPath, statePath, null);
                }
                else
                {
                    File.Move(temporaryPath, statePath);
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

        private static string GetPlacementCancellationPath(string jobPath) =>
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LCSC2AD",
                "placement-cancel",
                Path.GetFileName(jobPath) + ".cancel");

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
        private static extern bool UpdateWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out Point point);

        [DllImport("user32.dll")]
        private static extern bool ScreenToClient(IntPtr hWnd, ref Point point);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out Rect rect);

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(Point point);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetParent(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EnumChildWindows(IntPtr parentWindow, EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr", SetLastError = true)]
        private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int index, IntPtr value);

        [DllImport("user32.dll", EntryPoint = "SetWindowLong", SetLastError = true)]
        private static extern int SetWindowLong32(IntPtr hWnd, int index, int value);

        [DllImport("user32.dll")]
        private static extern IntPtr CallWindowProc(
            IntPtr previousWindowProc,
            IntPtr hWnd,
            uint message,
            IntPtr wParam,
            IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder className, int maxCount);

        [DllImport("user32.dll")]
        private static extern uint GetDoubleClickTime();

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc callback, IntPtr module, uint threadId);

        [DllImport("user32.dll", EntryPoint = "SetWindowsHookEx", SetLastError = true)]
        private static extern IntPtr SetWindowsHookExKeyboard(int idHook, LowLevelKeyboardProc callback, IntPtr module, uint threadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hook);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int GetMessage(out NativeMessage message, IntPtr window, uint minFilter, uint maxFilter);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string moduleName);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);

        private delegate IntPtr LowLevelMouseProc(int code, IntPtr message, IntPtr data);

        private delegate IntPtr LowLevelKeyboardProc(int code, IntPtr message, IntPtr data);

        private delegate IntPtr WindowProc(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam);

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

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

        [StructLayout(LayoutKind.Sequential)]
        private struct KbdLlHookStruct
        {
            public uint VirtualKeyCode;
            public uint ScanCode;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeMessage
        {
            public IntPtr Window;
            public uint Message;
            public UIntPtr WParam;
            public IntPtr LParam;
            public uint Time;
            public Point Point;
            public uint Private;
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
