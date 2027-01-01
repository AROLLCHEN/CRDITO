using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;
using Lcsc2Ad.App.ViewModels;

namespace Lcsc2Ad.App;

public partial class LibraryWindow
{
    private bool EditDialog(string title,StackPanel form,string action="保存",double width=512)
    {
        var window = new Window { Owner=this, Title=title, Width=width, SizeToContent=SizeToContent.Height,
            ResizeMode=ResizeMode.NoResize, WindowStartupLocation=WindowStartupLocation.CenterOwner,
            ShowInTaskbar=false, Background=Background, Foreground=Foreground };
        var save = new Button { Content=action,Style=(Style)FindResource("PrimaryButton"),MinWidth=80,IsDefault=true };
        save.Click+=(_,_)=>window.DialogResult=true;
        var actions = new StackPanel { Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,
            Margin=new Thickness(16,8,16,16), Children = {
                new Button { Content="取消",IsCancel=true,MinWidth=72,Margin=new Thickness(0,0,8,0) },save } };
        DockPanel.SetDock(actions,Dock.Bottom);
        window.Content=new DockPanel { Background=Background, Children = { actions, new ScrollViewer { Content=form, Margin=new Thickness(16,8,16,8),
            MaxHeight=Math.Min(620,SystemParameters.WorkArea.Height-160), VerticalScrollBarVisibility=ScrollBarVisibility.Auto } } };
        return window.ShowDialog()==true;
    }

    private static TextBlock Label(StackPanel form,string name)
    {
        var text = new TextBlock { Text=name, Margin=new Thickness(0,10,0,4), TextWrapping=TextWrapping.Wrap };
        form.Children.Add(text);
        return text;
    }

    private static TextBox Field(StackPanel form,string name,string value)
    {
        Label(form,name);
        var input = new TextBox { Text=value,MaxLength=512,MinHeight=32,VerticalContentAlignment=VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(input,name);
        form.Children.Add(input);
        return input;
    }

    private void Project_Click(object sender,RoutedEventArgs e)
    {
        _vm.RefreshBridge();
        var project = _vm.CurrentProject;
        var profile = _vm.CurrentProfile;
        var capture = _vm.CadenceMode;
        var form = new StackPanel();
        var heading = Label(form,project ?? "未连接工程");
        heading.FontWeight=FontWeights.SemiBold;
        var target = _vm.OutputPaths;
        Label(form,"当前写入目标\n"+target.Schematic+"\n"+target.Board);
        void Pick(string label, string? path, string? filter, Action<string?> change)
        {
            Label(form,label);
            var row=new DockPanel();
            var browse = new Button { Content="选择…",Margin=new Thickness(6,0,0,0) };
            var clear = new Button { Content="默认",Margin=new Thickness(6,0,0,0) };
            var value=new TextBox { Text=path ?? "默认",IsReadOnly=true,ToolTip=path,VerticalContentAlignment=VerticalAlignment.Center };
            void Set(string? selected)
            {
                change(selected);
                value.Text=selected ?? "默认";
                value.ToolTip=selected;
            }
            clear.Click+=(_,_)=>Set(null);
            browse.Click+=(_,_)=>{
                var dialogOwner=Window.GetWindow(row);
                if (filter==null)
                {
                    var picker = new Microsoft.Win32.OpenFolderDialog { Title=label };
                    if (picker.ShowDialog(dialogOwner)==true) Set(picker.FolderName);
                    return;
                }
                var file = new Microsoft.Win32.OpenFileDialog { Title=label,Filter=filter };
                if (file.ShowDialog(dialogOwner)==true) Set(file.FileName);
            };
            foreach(var b in new[]{clear,browse}) { DockPanel.SetDock(b,Dock.Right); row.Children.Add(b); }
            row.Children.Add(value);
            row.IsEnabled=project!=null;
            form.Children.Add(row);
        }
        Pick("封装来源 · 供放置时选择",profile.PatternSource,capture?null:"封装库|*.PcbLib",
            x=>profile=profile with { PatternSource=x });
        if (capture)
        {
            var configure = new Button { Content="设置 OLB 名称、目录与合并方式…", HorizontalAlignment=HorizontalAlignment.Left,
                Margin=new Thickness(0,12,0,0),IsEnabled=project!=null };
            configure.Click+=(_,_)=>{
                var edit=new CaptureLibraryWindow(profile.Capture ?? _vm.CaptureLibraries,project) { Owner=Window.GetWindow(configure) };
                if(edit.ShowDialog()==true)
                {
                    profile=profile with { Capture=edit.Settings };
                    configure.Content=edit.Settings.Separate ? "每个器件独立 OLB" : edit.Settings.Name;
                }
            };
            form.Children.Add(configure);
            Pick("新建封装写入目录",profile.CaptureOutput,null,x=>profile=profile with { CaptureOutput=x });
        }
        else
        {
            Pick("写入原理图库",profile.Schematic,"符号库|*.SchLib",x=>profile=profile with { Schematic=x });
            Pick("写入封装库",profile.Pcb,"封装库|*.PcbLib",x=>profile=profile with { Pcb=x });
        }
        if (_vm.ProjectHistory.Any(p=>p.UseProjectPaths))
        {
            Label(form,"已保存的工程配置");
            form.Children.Add(new ListBox { MaxHeight=105,ItemsSource=_vm.ProjectHistory.Where(p=>p.UseProjectPaths).Select(p=>p.Project+
                "\n"+(p.Schematic ?? p.CaptureOutput ?? "个人总库")).ToArray() });
        }
        if (!EditDialog("工程库 · "+_vm.ModeTitle,form,project==null?"关闭":"保存配置",612) || project==null) return;
        Run(async ()=>
        {
            await _vm.SaveProjectAsync(profile);
            FillSources(ProjectScope);
        });
    }

    private void EditProfile_Click(object sender,RoutedEventArgs e)
    {
        var rows=Selected;
        if (rows.Length==0) return;
        var many=rows.Length>1;
        var form=new StackPanel();
        var old=many ? new PartProfile() : rows[0].Profile;
        Label(form,"审核状态");
        var states = new List<string> { "未检查","已检查","已验证","已停用" };
        if (many || rows[0].Review=="待复核") states.Insert(0,"保持原状态");
        var review=new ComboBox { ItemsSource=states,SelectedIndex=many||rows[0].Review=="待复核"?0:states.IndexOf(old.Review) };
        form.Children.Add(review);
        var category=Field(form,"器件分类",old.Category);
        var tags=Field(form,"标签",old.Tags);
        var alternatives=Field(form,"替代料 · 供人工核对",old.Alternatives);
        var notes=Field(form,"备注",old.Notes);
        if (!EditDialog(many?$"编辑 {rows.Length} 个器件":rows[0].Part.ManufacturerPartNumber,form)) return;
        string Edit(TextBox input,string prior) => many&&input.Text.Trim().Length==0 ? prior : input.Text.Trim();
        var state=review.SelectedItem as string;
        var keep=state is "保持原状态" or null;
        var edits = rows.ToDictionary(r=>r.Part.SourcePartId,r=>new PartProfile(
            Edit(category,r.Profile.Category),Edit(tags,r.Profile.Tags),Edit(notes,r.Profile.Notes),
            keep?r.Profile.Review:state!, Edit(alternatives,r.Profile.Alternatives), keep?r.Profile.ReviewedHash:r.Part.ContentHash));
        Run(async ()=>
        {
            await _vm.SaveProfilesAsync(edits);
            await ReloadAsync();
        });
    }


    private void UpdateOnline_Click(object sender,RoutedEventArgs e)
    {
        if (Selected is not [var row] || !Notices.Confirm(this,"重新获取该器件并将完整的新版本设为当前版本，旧版本保留。",
                "更新 "+row.Part.SourcePartId,"获取并保存")) return;
        Run(async ()=> { await _vm.SaveVersionAsync(row.Part,true); await ReloadAsync(); });
    }

    private void History_Click(object sender,RoutedEventArgs e)
    {
        if (Selected is not [var row]) return;
        Run(async ()=>
        {
            var versions=await _vm.VersionsAsync(row.Part.SourcePartId);
            var usage=await _vm.UsageAsync(row.Part.SourcePartId);
            var form=new StackPanel();
            if (usage.Length>0)
            {
                Label(form,"最近提交工程与导出记录 · 提交不代表已落件");
                form.Children.Add(new ListBox { ItemsSource=usage,MaxHeight=148 });
            }
            if (versions.Count==0)
            {
                Label(form,"暂无历史版本");
                EditDialog("使用记录 · "+row.Part.SourcePartId,form,"关闭");
                return;
            }
            Label(form,"历史版本");
            var list=new ListBox { ItemsSource=versions.Select(v=>$"{v.Saved.LocalDateTime:yyyy-MM-dd HH:mm:ss}    {v.Revision[..12]}    "+
                $"{v.Part.Symbol?.Pins.Count} 引脚  ·  {v.Part.Footprint?.Pads.Count} 焊盘"+(v.Revision==row.Part.LibraryRevision?"    当前":"")).ToArray(),
                MaxHeight=276,SelectedIndex=0 };
            form.Children.Add(list);
            if (!EditDialog("版本记录 · "+row.Part.SourcePartId,form,"使用选中版本") || list.SelectedIndex<0) return;
            var part=versions[list.SelectedIndex].Part;
            if(part.LibraryRevision!=row.Part.LibraryRevision) { await _vm.SaveVersionAsync(part); await ReloadAsync(); }
        });
    }

    private void Compare_Click(object sender,RoutedEventArgs e)
    {
        if (NativeTable.SelectedItem is not LibraryItem a) return;
        var choices=_native.Where(x=>x!=a).OrderByDescending(x=>x.Name==a.Name).ThenBy(x=>x.Name).ToArray();
        if (choices.Length==0) { Notices.Details(this,"请先添加另一个封装。","封装比较"); return; }
        var form=new StackPanel();
        var filter=Field(form,"选择对照封装","");
        var list=new ListBox { MaxHeight=276 };
        form.Children.Add(list);
        var filtered=choices;
        void Filter()
        {
            filtered=choices.Where(x=>x.SearchText.Contains(filter.Text,StringComparison.OrdinalIgnoreCase)).ToArray();
            list.ItemsSource=filtered.Select(x=>x.Name+"    "+(x.Component?.SourcePartId ?? x.File)).ToArray();
            list.SelectedIndex=0;
        }
        filter.TextChanged+=(_,_)=>Filter();
        Filter();
        if(!EditDialog("比较 · "+a.Name,form,"比较") || list.SelectedIndex<0)return;
        var b=filtered[list.SelectedIndex];
        Run(async ()=>
        {
            async Task<LandPattern> Load(LibraryItem item) => (item.Component is {} part
                ? (await _vm.ReadDetailsAsync(part,_lifetime.Token)).Pattern
                : item.Pattern ?? await LoadDrawingAsync(item.File,_lifetime.Token))
                ?? throw new InvalidDataException("缺少焊盘数据。");
            var left=await Load(a);
            var right=await Load(b);
            var content=new StackPanel();
            Label(content,"蓝色  "+a.Name+"    /    橙色  "+b.Name+"    ·    同原点，单位 mm");
            var canvas=new Grid { Height=240,Margin=new Thickness(0,8,0,0),Background=Brushes.White };
            var bounds=Rect.Empty;
            var paths=new List<(GeometryGroup Shape,Brush Color)>();
            foreach(var (board,color) in new[] { (left,Brushes.DodgerBlue),(right,Brushes.DarkOrange) })
            {
                var g=new GeometryGroup { FillRule=FillRule.Nonzero };
                foreach(var pad in board.Pads)
                {
                    var geo=new RectangleGeometry(new Rect(pad.X-pad.Width/2,-pad.Y-pad.Height/2,pad.Width,pad.Height))
                        { Transform=new RotateTransform(-pad.Rotation,pad.X,-pad.Y) };
                    g.Children.Add(geo);
                }
                bounds.Union(g.Bounds);
                paths.Add((g,color));
            }
            if (bounds.IsEmpty || bounds.Width<=0 || bounds.Height<=0) throw new InvalidDataException("无可比较的焊盘。");
            var scale=Math.Min(530/bounds.Width,220/bounds.Height);
            foreach(var (shape,color) in paths)
            {
                shape.Transform=new MatrixTransform(scale,0,0,scale,280-(bounds.Left+bounds.Width/2)*scale,120-(bounds.Top+bounds.Height/2)*scale);
                canvas.Children.Add(new System.Windows.Shapes.Path { Data=shape,Fill=color,Opacity=0.52,Stroke=color,StrokeThickness=1 });
            }
            content.Children.Add(canvas);
            var one=LibraryAudit.PadDescription(left);
            var two=LibraryAudit.PadDescription(right);
            var leftCounts=one.CountBy(x=>x).ToDictionary();
            var rightCounts=two.CountBy(x=>x).ToDictionary();
            var differences=leftCounts.Keys.Union(rightCounts.Keys)
                .Select(key=>(Text:key,Count:leftCounts.GetValueOrDefault(key)-rightCounts.GetValueOrDefault(key)))
                .Where(x=>x.Count!=0).Select(x=>(x.Count>0?"蓝  ":"橙  ")+x.Text).ToArray();
            Label(content,$"焊盘外接尺寸叠加 · {differences.Length} 项参数差异。未比较异形轮廓、丝印或 3D。");
            if(differences.Length!=0) content.Children.Add(new ListBox { ItemsSource=differences,MaxHeight=175 });
            EditDialog("封装比较",content,"关闭",620);
        });
    }
    private void Archive_Click(object sender,RoutedEventArgs e)
    {
        var save=new Microsoft.Win32.SaveFileDialog { FileName=$"CRDITO-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
            Filter="器件库备份|*.zip",OverwritePrompt=false,Title="备份器件、源文件、历史版本与引用清单（不含外部库文件）" };
        if (save.ShowDialog(this)!=true) return;
        Run(async ()=>
        {
            var missing=await _vm.ArchiveAsync(save.FileName);
            if (missing==0) Notices.Success(this,"已保存器件、版本和引用清单。外部库需单独保留。","备份完成");
            else Notices.Warning(this,$"有 {missing} 个文件缺失或不在库中，备份不完整。","请检查备份");
        });
    }

    private void Restore_Click(object sender,RoutedEventArgs e)
    {
        var open=new Microsoft.Win32.OpenFileDialog { Filter="器件库备份|*.zip",Title="选择可信的 CRDITO 备份" };
        if(open.ShowDialog(this)!=true)return;
        var parent=new Microsoft.Win32.OpenFolderDialog { Title="选择存放恢复副本的位置" };
        if(parent.ShowDialog(this)!=true)return;
        var links=new CheckBox { Content="一并补充外部引用和预览关联", Margin=new Thickness(0,10,0,0) };
        if (!Notices.Confirm(this,"将备份解压到新目录，再合并到个人总库。已有器件保留当前版本，工程写入配置不会自动启用。",
                "合并器件库","合并",links)) return;
        Run(async ()=>
        {
            await _vm.RestoreAsync(open.FileName,parent.FolderName,links.IsChecked==true);
            Search.Clear();
            ModelFilter.SelectedIndex=0;
            AllTab.IsChecked = true;
            await ReloadAsync("全部器件");
        });
    }
}
