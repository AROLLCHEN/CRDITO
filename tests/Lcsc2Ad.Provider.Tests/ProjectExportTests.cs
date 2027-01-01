using System.Text;
using System.Xml.Linq;
using Lcsc2Ad.Providers.Models;
using OpenMcdf;
using static Lcsc2Ad.Altium.NativeAltiumStorage;

namespace Lcsc2Ad.Provider.Tests;

public sealed class ProjectExportTests : IDisposable
{
    private readonly DirectoryInfo _dir=Directory.CreateTempSubdirectory("project-export-");
    public void Dispose() => _dir.Delete(true);

    [Fact]
    public void CountOnlyPlacedCaptureSymbolsOnceAndLeaveUnmanagedSymbolsAlone()
    {
        var doc=XDocument.Parse("""
            <Design><Cache><Package><Defn name="U1" sourceLibName="A.olb" pcbFootprint="SOIC8"/>
             <SymbolUserProp><Defn name="LCSC Part" val="C123"/></SymbolUserProp></Package>
             <Package><Defn name="Unused" sourceLibName="A.olb" pcbFootprint="SOP"/>
             <SymbolUserProp><Defn name="LCSC Part" val="C999"/></SymbolUserProp></Package></Cache>
             <Page><PartInst><Defn pkgName="U1" libName="a.olb"/></PartInst>
             <PartInst><Defn pkgName="U1" libName="A.olb"/></PartInst>
             <PartInst><Defn pkgName="Other" libName="b.olb"/></PartInst></Page></Design>
            """);
        var skipped=new HashSet<string>();
        Assert.Equal("C123",Assert.Single(CaptureProject.Placed(doc,skipped)).Id);
        Assert.Contains("Other",skipped);
        doc.Descendants("PartInst").First().Add(XElement.Parse("""
            <PartInstUserProp><Defn name="PCB Footprint" val="different"/></PartInstUserProp>
            """));
        Assert.Throws<InvalidDataException>(()=>CaptureProject.Placed(doc,skipped));
    }

    [Fact]
    public void ProjectSearchPathTakesPriorityWithoutLosingOriginalEntries()
    {
        if(!OperatingSystem.IsWindows())return;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var ini=Path.Combine(_dir.FullName,"Capture.ini");
        var env=Path.Combine(_dir.FullName,"env");
        var backups=Path.Combine(_dir.FullName,"logs");
        var a=_dir.CreateSubdirectory("Shared").FullName;
        var b=_dir.CreateSubdirectory("Local").FullName;
        File.WriteAllText(ini,"[Allegro Footprints]\r\nDir0=C:\\old\r\n",Encoding.GetEncoding(0));
        File.WriteAllText(env,"set psmpath = $psmpath D:/old\r\n### User Preferences section\r\n",Encoding.GetEncoding(0));
        foreach(var path in new[]{a,b,a,a}) CadenceSearchPaths.Configure(ini,env,path,backups,true);
        var entries=File.ReadAllLines(ini,Encoding.GetEncoding(0));
        Assert.Contains("Dir0="+a,entries);
        Assert.Contains("Dir1=C:\\old",entries);
        Assert.Contains("Dir2="+b,entries);
        var variables=File.ReadAllLines(env,Encoding.GetEncoding(0));
        Assert.Single(variables,x=>x=="# CRDITO active library");
        Assert.Contains("set padpath = "+a.Replace('\\','/')+" $padpath",variables);
        Assert.Contains("set psmpath = $psmpath D:/old",variables);
        Assert.Equal(3,Directory.GetDirectories(backups).Length);
    }

    [Fact]
    public void AltiumReadsOnlyListedSheetsAndRelinksOnlyTheManagedPart()
    {
        var folder=_dir.FullName;
        var project=Path.Combine(folder,"Demo.PrjPcb");
        var sheet=Path.Combine(folder,"Main.SchDoc");
        var target=Path.Combine(folder,"copy.SchDoc");
        var sch=Path.Combine(folder,"Bundle","LCSC2AD.SchLib");
        var pcb=Path.Combine(folder,"Bundle","LCSC2AD.PcbLib");
        File.WriteAllText(project,"[Document1]\r\nDocumentPath=Main.SchDoc\r\n[Document2]\r\nDocumentPath=A.PcbDoc\r\n",Encoding.UTF8);
        Assert.Equal(sheet,Assert.Single(AltiumProject.Sheets(project)));
        AltiumProject.LinkProject(project,project+".new",sch,pcb);
        var links=File.ReadAllText(project+".new");
        Assert.Contains("DocumentPath=A.PcbDoc",links);
        Assert.Contains("DocumentPath="+Path.GetRelativePath(folder,pcb),links);
        Assert.Contains("DocumentPath="+Path.GetRelativePath(folder,sch),links);
        string[] lines=["|HEADER=Protel", "|RECORD=31","|RECORD=1|LIBREFERENCE=IC|SOURCELIBRARYNAME=old.SchLib",
            "|RECORD=41|OWNERINDEX=1|NAME=LCSC Part Number|TEXT=C100",
            "|RECORD=44|OWNERINDEX=1", "|RECORD=45|OWNERINDEX=3|MODELTYPE=PCBLIB|MODELNAME=SOIC8|ISCURRENT=T",
            "|RECORD=1|LIBREFERENCE=Unmanaged|SOURCELIBRARYNAME=keep.SchLib"];
        using(var doc=RootStorage.Create(sheet,OpenMcdf.Version.V3,StorageModeFlags.None))
        {
            Write(doc,"FileHeader",lines.SelectMany(s=>Block(s.Split('|'))).ToArray());
            Write(doc,"Auxiliary",[1,2,3]);
        }
        var skipped=new HashSet<string>();
        var row=Assert.Single(AltiumProject.Scan(sheet,skipped,target,sch,pcb,new HashSet<string>{"C100"}));
        Assert.Equal("SOIC8",row.Pattern);
        Assert.Equal("LCSC2AD.SchLib",Assert.Single(AltiumProject.Scan(target,skipped)).Source);
        Assert.Contains("Unmanaged",skipped);
        using var result=OpenSource(target);
        Assert.Equal(new byte[]{1,2,3},Read(result,"Auxiliary"));
        var bytes=Encoding.Latin1.GetString(Read(result,"FileHeader"));
        Assert.Contains("MODELDATAFILEENTITY1=LCSC2AD.PcbLib",bytes);
        Assert.Contains("SOURCELIBRARYNAME=keep.SchLib",bytes);
    }
}
