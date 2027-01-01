using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Providers;
using Lcsc2Ad.Core.Validation;
using Lcsc2Ad.Core.Versioning;
using Lcsc2Ad.Ipc;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Preview;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App.ViewModels;

public sealed partial class MainViewModel
{
    private sealed record WidthEdit(string BaseHash, Dictionary<int,int> Steps, string Source, string Hash,
        SymbolModel Symbol, AltiumSchematicPreviewScene Preview)
    {
        public ComponentRecord Apply(ComponentRecord original)
        {
            if (original.ContentHash != BaseHash || original.PreviewScene == null)
                throw new InvalidOperationException("源器件已更新，请重新核对符号宽度。");
            return original with { ContentHash = Hash, Symbol = Symbol,
                PreviewScene = original.PreviewScene with { Schematic = Preview } };
        }

        public async Task<string> WriteAsync(string folder, CancellationToken token)
        {
            var path = Path.Combine(folder,"adjusted.symbol.jsonl");
            await File.WriteAllTextAsync(path, Source, token);
            return path;
        }
    }

    private readonly Dictionary<string,WidthEdit> _widthEdits = new(StringComparer.OrdinalIgnoreCase);
    private bool _editingWidth;
    internal JlcEdaOnlineProvider PreviewProvider => _jlcEdaProvider;
    private WidthEdit? WidthFor(ComponentRecord part) =>
        _widthEdits.TryGetValue(part.SourcePartId, out var edit) && edit.BaseHash == part.ContentHash ? edit : null;

    public bool CanAdjustSymbol => CanActOnCurrent && HasCompleteSelection && SelectedComponent is
        { Symbol.Pins.Count: >= 3, PreviewScene.Schematic: not null };

    internal ComponentRecord? SymbolForPreview => SelectedComponent is { } current && AdMode && WidthFor(current) is { } edit
        ? edit.Apply(current) : SelectedComponent;
    internal int WidthStep(int unit) => SelectedComponent is { } item ?
        WidthFor(item)?.Steps.GetValueOrDefault(unit) ?? 0 : 0;

    internal async Task ChangeWidthAsync(int unit, int delta)
    {
        if (_editingWidth || !CanActOnCurrent || !AdMode || IsLoadingSelectedModel ||
            SelectedComponent is not { Symbol: not null, PreviewScene.Schematic: not null } part ||
            part.Source != JlcEdaOnlineProvider.SourceName) return;
        var before = WidthFor(part);
        var changes = before == null ? new Dictionary<int,int>() : new(before.Steps);
        var count = delta == 0 ? 0 : Math.Clamp(changes.GetValueOrDefault(unit) + delta, 0, 40);
        if (count == changes.GetValueOrDefault(unit)) return;
        if (count == 0) changes.Remove(unit); else changes[unit] = count;
        _editingWidth = true;
        RefreshCurrentActions();
        try
        {
            if (changes.Count == 0) _widthEdits.Remove(part.SourcePartId);
            else
            {
                var provider = _jlcEdaProvider;
                var token = _previewLifetime.Token;
                var bundle = await provider.GetBundleAsync(part.SourcePartId, token);
                if (bundle.SymbolSourcePath == null || bundle.FootprintSourcePath == null ||
                    bundle.Component.ContentHash != part.ContentHash) throw new InvalidDataException("源文件已变化，请刷新器件。");
                var temp = Directory.CreateTempSubdirectory("CRDITO-symbol-");
                try
                {
                    var original = await File.ReadAllTextAsync(bundle.SymbolSourcePath,token);
                    var source = await Task.Run(()=>SymbolBodyWidth.Apply(original,changes),token);
                    var symbol = EasyEdaProParser.ParseSymbol(source);
                    var file = Path.Combine(temp.FullName,"symbol.jsonl");
                    await File.WriteAllTextAsync(file,source,token);
                    var preview = await DirectLibraryExporter.ExportPreviewSceneAsync(part.ManufacturerPartNumber,
                        file,bundle.FootprintSourcePath,Path.Combine(temp.FullName,"scene.json"),token);
                    if (provider != _jlcEdaProvider || !ReferenceEquals(SelectedComponent,part) || !AdMode) return;
                    var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                        Encoding.UTF8.GetBytes(part.ContentHash + "|" + source))).ToLowerInvariant();
                    _widthEdits[part.SourcePartId] = new(part.ContentHash,changes,source,hash,symbol,preview.Schematic!);
                }
                finally { temp.Delete(true); }
            }
            OnPropertyChanged(nameof(SymbolForPreview));
        }
        finally
        {
            _editingWidth = false;
            RefreshCurrentActions();
        }
    }

    private Task? _activeLoad;
    private ComponentRecord? _loadingPart;
    private JlcEdaResourceBundle? _geometry;
    private TaskCompletionSource? _geometryReady;
    private TaskCompletionSource<ComponentRecord?>? _modelsReady;
    private readonly HashSet<CancellationTokenSource> _placedDownloads = [];

    private void CancelPreviewDownload()
    {
        var old = Interlocked.Exchange(ref _modelCancellation, null);
        if (old != null && !_placedDownloads.Contains(old)) old.Cancel();
    }
    internal bool DownloadingStep => _geometry != null && _modelsReady is { Task.IsCompleted: false };

    internal async Task WaitForPlacementGeometryAsync()
    {
        if (SelectedComponent is { Symbol: not null, Footprint: not null } && !IsLoadingSelectedModel) return;
        var load = LoadSelectedModelsAsync();
        if (_geometryReady != null) await Task.WhenAny(load, _geometryReady.Task);
        else await load;
    }

    public Task LoadSelectedModelsAsync()
    {
        if (ReferenceEquals(SelectedComponent, _loadingPart) && _activeLoad is { IsCompleted: false }
            && _modelCancellation is { IsCancellationRequested: false })
            return _activeLoad;
        _loadingPart = SelectedComponent;
        _geometryReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _modelsReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return _activeLoad = LoadSelectedCoreAsync(_geometryReady, _modelsReady);
    }

    private async Task LoadSelectedCoreAsync(TaskCompletionSource geometryReady, TaskCompletionSource<ComponentRecord?> modelsReady)
    {
        var selected = SelectedComponent;
        if (selected is null ||
            !string.Equals(selected.Source, JlcEdaOnlineProvider.SourceName, StringComparison.Ordinal) ||
            HasReusableModels(selected))
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        CancelPreviewDownload();
        _modelCancellation = cancellation;
        var sourcePartId = selected.SourcePartId;
        var stopwatch = Stopwatch.StartNew();
        IsLoadingSelectedModel = true;
        RefreshSelectedComponentState(selected);
        StatusMessage = $"正在按需加载 {sourcePartId} 的原理图、封装和 3D 模型…";
        try
        {
            var library = _library;
            var local = IsLocal;
            var persisted = local
                ? (await LocalPreviewAsync(selected).WaitAsync(cancellation.Token))?.Component
                : _jlcEdaProvider.RecentModel(selected) ?? (await Task.Run(() => library.GetAsync(
                    JlcEdaOnlineProvider.SourceName, sourcePartId, cancellation.Token), cancellation.Token))?.Component;
            cancellation.Token.ThrowIfCancellationRequested();
            if (!IsSameSelectedComponent(sourcePartId)) return;
            var restoredFromCache = persisted is not null &&
                                    HasReusableModels(persisted) &&
                                    _jlcEdaProvider.MatchesSelection(selected,persisted) &&
                                    _jlcEdaProvider.TryRestoreCachedBundle(persisted);
            if (local && !restoredFromCache)
                throw new InvalidDataException("器件已移除或缓存不完整，请刷新本地库。");
            if (!restoredFromCache && persisted is not null)
                _jlcEdaProvider.Forget(sourcePartId);
            var progress = new Progress<JlcEdaResourceBundle>(partial =>
            {
                if (_modelCancellation != cancellation || cancellation.IsCancellationRequested ||
                    !ReferenceEquals(SelectedComponent, selected) || modelsReady.Task.IsCompleted) return;
                _geometry = partial;
                _loadingPart = partial.Component;
                IsLoadingSelectedModel = false;
                SelectedComponent = partial.Component;
                StatusMessage = $"已加载 {sourcePartId} 原理图及封装，正在后台下载 3D 模型…";
                geometryReady.TrySetResult();
            });
            var bundle = await _jlcEdaProvider.GetSelectedBundleAsync(selected, cancellation.Token, progress);
            if (_modelCancellation != cancellation ||
                SelectedComponent is not { } current ||
                !string.Equals(current.SourcePartId, sourcePartId, StringComparison.OrdinalIgnoreCase))
            {
                // A placement can still be waiting for this model after the
                // selection changes. Only the placement decides whether to save it.
                if (_placedDownloads.Contains(cancellation))
                    modelsReady.TrySetResult(bundle.Component);
                return;
            }

            var index = Results.IndexOf(SelectedResult ?? current);
            if (index >= 0)
            {
                if (local)
                {
                    _candidates[sourcePartId] = bundle.Component;
                }
                else if (_candidates.TryGetValue(sourcePartId, out var row))
                {
                    // A cached model can predate search facets or contain stale price and stock.
                    var enriched = bundle.Component with
                    {
                        SearchAttributes = row.SearchAttributes.Count > 0 ? row.SearchAttributes : bundle.Component.SearchAttributes,
                        Stock = row.Stock, PriceTiers = row.PriceTiers,
                        Category = row.Category, Manufacturer = row.Manufacturer, PackageName = row.PackageName
                    };
                    _candidates[sourcePartId] = enriched;
                    bundle = bundle with { Component = enriched };
                }
                if (local && _localIndex is { } cards)
                {
                    var pos = Array.FindIndex(cards, c => ReferenceEquals(c.Part, selected));
                    if (pos >= 0) cards[pos] = cards[pos] with { Part = bundle.Component };
                }
            }

            _loadingPart = bundle.Component;
            IsLoadingSelectedModel = false;
            SelectedComponent = bundle.Component;
            ReconcileSelectedComponentWithResults();
            geometryReady.TrySetResult();
            modelsReady.TrySetResult(bundle.Component);
            if (_modelCancellation != cancellation || !IsSameSelectedComponent(sourcePartId))
            {
                return;
            }

            if (local && index >= 0 && index + 1 < Results.Count && !HasReusableModels(Results[index + 1]))
                _ = WarmPreviewAsync(Results[index + 1]);
            if (_modelCancellation != cancellation || !IsSameSelectedComponent(sourcePartId)) return;
            var modelText = bundle.Component.ThreeDModel is null ? "无 3D 模型" : "3D 模型已缓存";
            if (!_buildingJob && !IsPlacementInProgress)
                StatusMessage = $"{sourcePartId} {(restoredFromCache ? "本地" : "在线")}模型加载完成：" +
                            $"{bundle.Component.Symbol?.Pins.Count ?? 0} 引脚、" +
                            $"{bundle.Component.Footprint?.Pads.Count ?? 0} 焊盘，{modelText}。";
            var log = new StructuredLogEntry
            {
                ApplicationVersion = _applicationVersion,
                Level = "Information",
                Operation = local ? "model.local.load" : "model.online.load",
                CorrelationId = Guid.NewGuid().ToString("N"),
                SourcePartId = sourcePartId,
                Provider = JlcEdaOnlineProvider.SourceName,
                DurationMs = stopwatch.ElapsedMilliseconds,
                Result = "success",
                Properties = new Dictionary<string, object?>
                {
                    ["pinCount"] = bundle.Component.Symbol?.Pins.Count,
                    ["padCount"] = bundle.Component.Footprint?.Pads.Count,
                    ["has3D"] = bundle.Component.ThreeDModel is not null,
                    ["restoredFromPersistentCache"] = restoredFromCache
                }
            };
            // Quick placement awaits this load, not the write-through diagnostic flush.
            _ = Task.Run(() => WriteLogSafelyAsync(log));
            ReconcileSelectedComponentWithResults();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // 用户选择了另一个器件，不让旧请求覆盖新预览。
        }
        catch (Exception exception)
        {
            if (_modelCancellation != cancellation || !IsSameSelectedComponent(sourcePartId)) return;
            StatusMessage = $"E_MODEL_ONLINE：{exception.Message}";
            await WriteFailureLogSafelyAsync("model.online.load", "E_MODEL_ONLINE", exception, stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            _placedDownloads.Remove(cancellation);
            modelsReady.TrySetResult(null);
            if (_modelCancellation == cancellation)
            {
                if (_geometry != null) OnPropertyChanged(nameof(DownloadingStep));
                IsLoadingSelectedModel = false;
                RefreshSelectedComponentState(SelectedComponent);
            }

            Interlocked.CompareExchange(ref _modelCancellation, null, cancellation);
            cancellation.Dispose();
        }
    }

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ComponentRecord, ValidationResult> _previewChecks = new();
    private ValidationResult PreviewValidation(ComponentRecord component) =>
        _previewChecks.GetValue(component, static part => ModelValidator.Validate(part));

    private ComponentRecord? _validatedSelection;
    private void RefreshSelectedComponentState(ComponentRecord? component)
    {
        _validatedSelection = null;
        if (component is null)
        {
            ValidationSummary = "尚未选择模型";
            ValidationDetails = "尚未选择模型";
        }
        else if (IsLoadingSelectedModel)
        {
            ValidationSummary = "加载中";
            ValidationDetails = "正在获取原理图、PCB 封装和 3D 模型。";
        }
        else
        {
            var validation = PreviewValidation(component);
            if (validation.CanImport)
            {
                _validatedSelection = component;
                Remember(component);
            }
            ValidationSummary = validation.CanImport
                ? $"校验通过 · {component.Symbol?.Pins.Count ?? 0} 引脚 / {component.Footprint?.Pads.Count ?? 0} 焊盘"
                : $"校验失败 · {validation.ErrorCount} 个错误";
            ValidationDetails = string.Join(Environment.NewLine, validation.Issues.Select(issue => $"{issue.Code}：{issue.Message}"));
        }
        CreateJobCommand.NotifyCanExecuteChanged();
        RefreshCurrentActions();
        OnPropertyChanged(nameof(CanFavorite));
        OnPropertyChanged(nameof(CanDownloadSelected));
        OnPropertyChanged(nameof(HasDatasheetUrl));
    }

    public void ReconcileSelectedComponentWithResults()
    {
        var current = SelectedComponent;
        if (current is null)
        {
            return;
        }

        var canonical = Results.FirstOrDefault(item =>
            string.Equals(item.Source, current.Source, StringComparison.Ordinal) &&
            string.Equals(item.SourcePartId, current.SourcePartId, StringComparison.Ordinal));
        if (canonical is { Symbol: not null, Footprint: not null } &&
            (current.Symbol is null || current.Footprint is null))
        {
            SelectedComponent = canonical;
        }
    }
}
