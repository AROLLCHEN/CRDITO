using System.IO;
using System.Windows;
using System.Xml.Linq;
using Lcsc2Ad.App.ViewModels;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App;

public partial class LibraryWindow
{
    private void CommonSource_Click(object sender,RoutedEventArgs e)
    {
        if (NativeTable.SelectedItem is not LibraryItem item || item.CommonPartId() is not {} id) return;
        AllTab.IsChecked=true;
        Search.Text=id;
        if (Table.Items.Cast<MainViewModel.CatalogRow>().FirstOrDefault(r=>r.Part.SourcePartId==id) is {} row)
        {
            Table.SelectedItem=row;
            Table.ScrollIntoView(row);
            Summary.Text=$"通用器件 {id}";
        }
    }

    private void DualExport_Click(object sender,RoutedEventArgs e)
    {
        if (!BothFormats.IsEnabled || _busy || _transfer!=null) return;
        var dialog=new Microsoft.Win32.OpenFolderDialog { Title="选择保存位置，将新建 AD 和 Cadence 两个子目录" };
        if (dialog.ShowDialog(this)!=true) return;
        var ids=Selected.Select(x=>x.Part.SourcePartId).ToArray();
        if (ids.Length==0) return;
        var root=Path.Combine(dialog.FolderName,$"CRDITO_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}");
        Run(async ()=>
        {
            using var cancel=_transfer=new CancellationTokenSource();
            try
            {
                var info=await ExportBothAsync(ids,root,cancel.Token);
                Notices.Details(this,info,"AD + Cadence");
            }
            catch (OperationCanceledException)
            {
                Notices.Warning(this,"已停止。已生成的文件保留在 "+root,"导出取消");
            }
            finally { _transfer=null; }
        });
    }

    private async Task<string> ExportBothAsync(string[] ids,string root,CancellationToken token)
    {
        var lines=new List<string> { root };
        var settings=new BatchOptions(true,true,true,false,false,"auto",2);
        foreach(var target in new[]{"AD","Cadence"})
        {
            var cadence=target=="Cadence";
            token.ThrowIfCancellationRequested();
            SummaryLine.Kind=NoticeKind.Busy;
            Summary.Text=$"正在导出 {target}    ·    {ids.Length} 个器件";
            try
            {
                var directory=Directory.CreateDirectory(Path.Combine(root,target)).FullName;
                var results=await _vm.ExportBatchAsync(ids,directory,settings with { Cadence=cadence },null,token);
                var good=results.Where(x=>x.Error==null).ToArray();
                lines.Add($"{target}    成功 {good.Length} / {ids.Length}");
                lines.AddRange(results.Where(x=>x.Error!=null).Select(x=>x.Id+"  "+x.Error));
                if (!cadence || good.Length==0) continue;
                var xml=good[0].Files.Single(f=>Path.GetFileName(f)=="CRDITO.xml");
                if (Bin is {} bin && File.Exists(Path.Combine(bin,"orDb_Dll_Tcl64.dll")))
                {
                    var stage=Directory.CreateTempSubdirectory("crdito-dual-");
                    try
                    {
                        var olb=await CaptureLibrary.BuildAsync(bin,stage.FullName,XDocument.Load(xml),token);
                        File.Copy(olb,Path.ChangeExtension(xml,".olb"));
                        lines.Add("Capture OLB 已回读校验。");
                    }
                    finally
                    {
                        foreach(var file in new[]{"library.xml","convert.tcl","result.olb","check.xml"})
                            File.Delete(Path.Combine(stage.FullName,file));
                        if (!stage.EnumerateFileSystemInfos().Any()) stage.Delete();
                    }
                }
                else lines.Add("用 Capture 导入 CRDITO.xml 生成 OLB。");
                lines.Add("在 Allegro 中加载 CRDITO_allegro/CRDITO.il 生成封装。");
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                lines.Add($"{target} 未完整导出，{ex.Message}");
            }
        }
        token.ThrowIfCancellationRequested();
        var report=string.Join(Environment.NewLine,lines);
        await File.WriteAllTextAsync(Path.Combine(root,"导出结果.txt"),report,token);
        return report;
    }
}
