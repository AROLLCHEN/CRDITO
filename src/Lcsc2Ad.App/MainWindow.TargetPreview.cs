using System.IO;
using Lcsc2Ad.App.ViewModels;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App;

public partial class MainWindow
{
    private CancellationTokenSource? _targetPreview;
    private AltiumSchematicPreviewScene? _capturePreview;
    private AltiumFootprintPreviewScene? _patternPreview;
    private AltiumPreviewScene? _legacyScene;
    private JlcEdaOnlineProvider? _previewSource;
    private string? _captureKey;
    private AltiumSchematicDisplayOptions? _targetDisplay;
    private PlacementPatternOption? _targetPattern;

    private async Task UpdateTargetPreviewAsync()
    {
        var part=_viewModel.SelectedComponent;
        var display=_viewModel.SchematicDisplay;
        var choice=_viewModel.PreviewPattern;
        string? key=_viewModel.CadenceMode && part is { Source:JlcEdaOnlineProvider.SourceName, Symbol:not null, Footprint:not null }
            ? part.SourcePartId+"|"+(part.GeometryHash??part.ContentHash) : null;
        var provider=_viewModel.PreviewProvider;
        var legacy=choice is not {Custom:false} && JlcEdaOnlineProvider.NeedsNativePattern(part) ? part!.PreviewScene : null;
        if(key==_captureKey && _targetDisplay==display && _targetPattern==choice &&
            ReferenceEquals(_legacyScene,legacy) && ReferenceEquals(_previewSource,provider))return;
        _targetPreview?.Cancel();
        _legacyScene=legacy;
        _previewSource=provider;
        _captureKey=key;
        _capturePreview=null;
        _patternPreview=null;
        _targetPattern=choice;
        _targetDisplay=display;
        QueuePreviewRedrawAfterLayout();
        if(part==null || key==null && choice==null && legacy==null)return;
        using var pending=new CancellationTokenSource();
        _targetPreview=pending;
        var token=pending.Token;
        async Task SymbolAsync()
        {
            if(key==null)return;
            try
            {
                var item=await Task.Run(async ()=>{
                    var file=await provider.GetFootprintSourceAsync(part.SourcePartId,part,token);
                    if (!File.Exists(Path.Combine(Path.GetDirectoryName(file)!,part.SourcePartId+".capture-source.json")))
                        await Task.Delay(90,token);
                    var xml=await CadenceExporter.PreviewPackageAsync(part.SourcePartId,file,token);
                    return CadenceExporter.PreviewSymbol(xml,part.SourcePartId,display);
                },token);
                if(token.IsCancellationRequested)return;
                _capturePreview=item.Schematic;
                QueuePreviewRedrawAfterLayout();
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested){}
            catch(Exception ex)
            {
                if(!token.IsCancellationRequested)Notices.Warning(this,"当前显示嘉立创源图。"+ex.Message,"Capture 预览不可用");
            }
        }
        async Task PatternAsync()
        {
            try
            {
                if(choice?.File==null && legacy==null)return;
                var exe=_viewModel.AllegroExecutable;
                var scene=await Task.Run(async ()=>{
                    if(choice?.File is not {} file || choice.Custom && (!File.Exists(file) ||
                        file.EndsWith(".PcbLib",StringComparison.OrdinalIgnoreCase) &&
                        !NativeLibrary.PatternNames(file).Contains(choice.Name,StringComparer.OrdinalIgnoreCase)))
                        return legacy==null ? part.PreviewScene?.Footprint :
                            await provider.RefreshLegacyPatternAsync(part,token);
                    if(file.EndsWith(".PcbLib",StringComparison.OrdinalIgnoreCase))
                    {
                        var items=await NativeLibrary.ReadAsync(file,null,token);
                        return items.FirstOrDefault(i=>string.Equals(i.Name,choice.Name,StringComparison.OrdinalIgnoreCase))?.Pattern?.Scene;
                    }
                    var path=AllegroLocator.Find(exe) ?? throw new IOException("缺少 Allegro 本机读取工具。");
                    return (await CadenceLandPattern.ReadAsync(file,path,token)).Scene;
                },token);
                if(token.IsCancellationRequested)return;
                _patternPreview=scene ?? throw new InvalidDataException("库中没有所选封装。");
                QueuePreviewRedrawAfterLayout();
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested){}
            catch(Exception ex)
            {
                if(!token.IsCancellationRequested) Notices.Warning(this,ex.Message,
                    choice!=null ? "无法读取所选封装" : "正在显示旧版封装预览");
            }
        }
        try { await Task.WhenAll(SymbolAsync(),PatternAsync()); }
        finally { if (_targetPreview==pending) _targetPreview=null; }
    }
}
