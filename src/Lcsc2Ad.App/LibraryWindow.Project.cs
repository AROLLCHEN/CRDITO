using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Lcsc2Ad.App;

public partial class LibraryWindow
{
    private static string NextBundle(string? parent)
    {
        if(string.IsNullOrWhiteSpace(parent)) return "";
        var folder=Path.Combine(parent,"CRDITO");
        for(int i=2;Directory.Exists(folder)||File.Exists(folder);i++)
            folder=Path.Combine(parent,"CRDITO-"+i);
        return folder;
    }

    private void ProjectExport_Click(object sender,RoutedEventArgs e)
    {
        if(_busy) return;
        _vm.RefreshBridge();
        var project=_vm.CurrentProject ?? "";
        var form=new StackPanel();
        TextBox PathField(string label,string value,Action<TextBox> browse)
        {
            Label(form,label);
            var row=new DockPanel();
            var box=new TextBox { Text=value,VerticalContentAlignment=VerticalAlignment.Center };
            System.Windows.Automation.AutomationProperties.SetName(box,label);
            var button=new Button { Content="浏览…",Margin=new Thickness(8,0,0,0) };
            button.Click+=(_,_)=>browse(box);
            DockPanel.SetDock(button,Dock.Right);
            row.Children.Add(button);
            row.Children.Add(box);
            form.Children.Add(row);
            return box;
        }

        TextBox? destination=null;
        var source=PathField("工程文件",project,box=>
        {
            var dialog=new OpenFileDialog { Title="选择工程", Filter="原理图工程|*.dsn;*.PrjPcb" };
            if(dialog.ShowDialog(Window.GetWindow(box))!=true) return;
            box.Text=dialog.FileName;
            destination!.Text=NextBundle(Path.GetDirectoryName(box.Text));
        });
        source.IsReadOnly=true;
        destination=PathField("工程库目录",NextBundle(Path.GetDirectoryName(project)),box=>
        {
            var dialog=new OpenFolderDialog { Title="选择存放工程库的目录" };
            if(dialog.ShowDialog(Window.GetWindow(box))==true) box.Text=NextBundle(dialog.FolderName);
        });
        if(!EditDialog("从个人总库导出到工程",form,"下一步",620)) return;
        project=source.Text.Trim();
        var folder=destination.Text.Trim();
        if(!File.Exists(project)||!Path.IsPathFullyQualified(folder))
        {
            Notices.Warning(this,"请选择工程文件和工程库目录。","导出到工程");
            return;
        }
        var capture=Path.GetExtension(project).Equals(".dsn",StringComparison.OrdinalIgnoreCase);
        var bin=capture ? Bin : null;
        if(capture && bin==null)
        {
            try { bin=CapturePlacement.Connect().Bin; }
            catch(Exception ex) when(ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            { Notices.Warning(this,ex.Message,"未找到 Cadence"); return; }
        }
        var message=$"{project}\n\n{folder}\n\n请先保存并关闭此工程。将备份原文件，导出图页实际使用的器件并切换工程库路径。";
        if(!Notices.Confirm(this,message,"导出并关联工程库","导出并关联")) return;
        Run(async ()=>
        {
            ProjectExport.Content="正在导出…";
            try
            {
                var result=await _vm.ExportToProjectAsync(project,folder,bin,_lifetime.Token);
                FillSources(ProjectScope);
                Notices.Details(this,result,"工程库已关联");
            }
            finally {ProjectExport.Content="导出到工程…";}
        });
    }
}
