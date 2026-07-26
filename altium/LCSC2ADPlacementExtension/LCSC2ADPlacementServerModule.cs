using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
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
        private readonly IClient _client;
        private bool _dispatchInProgress;
        private DateTime _nextScanUtc = DateTime.MinValue;
        private string _lastDispatchedJob;
        private DateTime _lastDispatchUtc = DateTime.MinValue;

        public PluginServerModule(IClient client, string moduleName)
            : base(client, moduleName)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            WriteDiagnostic("extension loaded");
            WriteDiagnostic("placement idle polling started");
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

                if (!HasActiveSchematicDocument())
                {
                    return;
                }

                _dispatchInProgress = true;
                try
                {
                    DispatchBridge(pendingJob);
                    _lastDispatchedJob = pendingJob;
                    _lastDispatchUtc = DateTime.UtcNow;
                }
                finally
                {
                    _dispatchInProgress = false;
                }
            }
            catch (Exception exception)
            {
                _lastDispatchedJob = FindPendingPlacementJob();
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

            DispatchBridge(pendingJob);
            _lastDispatchedJob = pendingJob;
            _lastDispatchUtc = DateTime.UtcNow;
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
            DateTime.UtcNow - _lastDispatchUtc < TimeSpan.FromSeconds(4);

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

        private void DispatchBridge(string jobPath)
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
            ActivateHostWindow();
            FocusActiveSchematicView();
            WriteDiagnostic($"dispatching placement job {Path.GetFileName(jobPath)}");
            const int parameterCapacity = 4096;
            var command = new StringBuilder("RunScript", parameterCapacity);
            var parameters = new StringBuilder(
                $"ProjectName={bridgeProject}|ProcName=LCSC2ADBridge.pas>AutoPlacePendingComponents",
                parameterCapacity);
            launcher.LaunchCommand(command, parameters, parameterCapacity, runtimeClient.GetCurrentView());
            WriteDiagnostic($"bridge script returned for placement job {Path.GetFileName(jobPath)}");

            var artifact = WaitForCompletedPlacement(jobPath);
            WriteDiagnostic($"completed direct schematic placement; job={Path.GetFileName(jobPath)}; " +
                $"schlib={artifact.SchematicLibraryPath}; pcblib={artifact.PcbLibraryPath}; component={designItemId}");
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

        private static void ActivateHostWindow()
        {
            var handle = Process.GetCurrentProcess().MainWindowHandle;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            ShowWindow(handle, ShowWindowNormal);
            SetForegroundWindow(handle);
        }

        private const int ShowWindowNormal = 1;

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        private static string ReadBridgeDesignItemId(string jobPath)
        {
            var bridgePath = Path.Combine(jobPath, "altium-bridge.tsv");
            if (!File.Exists(bridgePath))
            {
                throw new FileNotFoundException("Placement bridge metadata is missing.", bridgePath);
            }

            foreach (var line in File.ReadLines(bridgePath, Encoding.Unicode))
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

        private static PlacementArtifact WaitForCompletedPlacement(string jobPath)
        {
            var jobId = Path.GetFileName(jobPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(jobId))
            {
                throw new InvalidDataException("Placement job has no stable id.");
            }

            var completedDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LCSC2AD", "jobs", "completed", jobId);
            var resultPath = Path.Combine(completedDirectory, "result.json");
            for (var attempt = 0; attempt < 100; attempt++)
            {
                if (File.Exists(resultPath))
                {
                    var result = File.ReadAllText(resultPath, Encoding.UTF8);
                    var state = ReadJsonString(result, "state");
                    if (!string.Equals(state, "completed", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            $"Altium library generation failed for {jobId}: {ReadJsonString(result, "message") ?? "unknown error"}");
                    }

                    var schematic = ReadJsonString(result, "schematicLibraryPath");
                    var pcb = ReadJsonString(result, "pcbLibraryPath");
                    if (!string.IsNullOrWhiteSpace(schematic) &&
                        !string.IsNullOrWhiteSpace(pcb) &&
                        File.Exists(schematic) && File.Exists(pcb))
                    {
                        return new PlacementArtifact(schematic, pcb);
                    }

                    throw new InvalidDataException("Completed placement result is missing valid SchLib/PcbLib paths.");
                }

                System.Threading.Thread.Sleep(100);
            }

            throw new TimeoutException($"Timed out waiting for completed placement job {jobId}.");
        }

        private static string ReadJsonString(string json, string propertyName)
        {
            var pattern = "\\\"" + Regex.Escape(propertyName) + "\\\"\\s*:\\s*\\\"((?:\\\\.|[^\\\"\\\\])*)\\\"";
            var match = Regex.Match(json, pattern, RegexOptions.CultureInvariant);
            return match.Success ? Regex.Unescape(match.Groups[1].Value) : null;
        }

        private static string UnescapeBridgeField(string value)
        {
            var builder = new StringBuilder(value.Length);
            var escaping = false;
            foreach (var character in value)
            {
                if (!escaping && character == '\\')
                {
                    escaping = true;
                    continue;
                }

                if (escaping)
                {
                    builder.Append(character == 't' ? '\t' : character == 'r' ? '\r' : character == 'n' ? '\n' : character);
                    escaping = false;
                }
                else
                {
                    builder.Append(character);
                }
            }

            if (escaping)
            {
                builder.Append('\\');
            }

            return builder.ToString();
        }

        private sealed class PlacementArtifact
        {
            public PlacementArtifact(string schematicLibraryPath, string pcbLibraryPath)
            {
                SchematicLibraryPath = schematicLibraryPath;
                PcbLibraryPath = pcbLibraryPath;
            }

            public string SchematicLibraryPath { get; }

            public string PcbLibraryPath { get; }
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
