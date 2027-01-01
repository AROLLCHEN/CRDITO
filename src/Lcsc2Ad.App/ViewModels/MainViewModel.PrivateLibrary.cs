using System.IO;
using System.Security.Cryptography;
using System.Text;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App.ViewModels;

public sealed partial class MainViewModel
{
    internal PrivateLibrarySettings? PrivateSettings => _settings.PrivateLibrary;

    // A saved token cannot be silently reused for another host or repository.
    private static byte[] Context(PrivateLibrarySettings target) =>
        Encoding.UTF8.GetBytes($"CRDITO\n{target.Kind}\n{target.Address}\n{target.User}");

    internal static PrivateLibrarySettings ProtectLibrary(PrivateLibrarySettings target,string secret)
    {
        if (target.Kind==PrivateStorage.Folder) return target with { ProtectedSecret=null,User="" };
        if (string.IsNullOrWhiteSpace(secret)) throw new ArgumentException("请输入应用密码或访问令牌。");
        return target with { ProtectedSecret=Convert.ToBase64String(
            ProtectedData.Protect(Encoding.UTF8.GetBytes(secret),Context(target),DataProtectionScope.CurrentUser)) };
    }

    internal static PrivateLibraryStore ConnectLibrary(PrivateLibrarySettings target)
    {
        var secret=target.ProtectedSecret is {} encrypted ? Encoding.UTF8.GetString(ProtectedData.Unprotect(
            Convert.FromBase64String(encrypted),Context(target),DataProtectionScope.CurrentUser)) : "";
        return new PrivateLibraryStore(target,secret);
    }

    internal static async Task<PrivateItem[]> ReadPrivateDirectoryAsync(PrivateLibrarySettings setting, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        using var link = ConnectLibrary(setting);
        var ct = timeout.Token;
        return await Task.Run(() => link.ListAsync(ct), ct).WaitAsync(ct);
    }

    internal async Task SavePrivateSettingsAsync(PrivateLibrarySettings? setting)
    {
        await _settingsStore.SaveAsync(BuildCurrentSettings() with { PrivateLibrary=setting });
        _settings=_settings with { PrivateLibrary=setting };
    }

    internal async Task UploadPartAsync(PrivateLibraryStore connection,ComponentRecord card,CancellationToken token)
    {
        var db=_library;
        var provider=_jlcEdaProvider;
        await Task.Run(async () =>
        {
            var part=(await db.GetAsync(card.Source,card.SourcePartId,token))?.Component;
            if (part==null || part.LibraryRevision!=card.LibraryRevision || part.ContentHash!=card.ContentHash)
                throw new InvalidOperationException("已选器件发生变化，请刷新列表。");
            var content=await PortableLibrary.PackAsync(provider,part,token);
            var item=PrivateItem.Create(part.SourcePartId,part.ManufacturerPartNumber,part.PackageName,content);
            await connection.WriteAsync(item,content,token);
            if (part.LibraryRevision!=null) await db.RecordPackageAsync(part,item,token);
        },token);
    }

    internal async Task<bool> RestorePrivatePartAsync(PrivateItem item,byte[] content,
        Func<string,bool> confirm,CancellationToken token)
    {
        CheckLibraryIdle();
        item.Verify(content);
        var db=_library;
        var provider=_jlcEdaProvider;
        var prior=(await db.GetAsync(JlcEdaOnlineProvider.SourceName,item.Id,token))?.Component;
        var part=await Task.Run(()=>PortableLibrary.UnpackAsync(content,item.Id,provider.ManagedRoot,token),token);
        if (prior?.LibraryRevision!=part.LibraryRevision && prior?.Symbol!=null)
        {
            if (!confirm($"本地已有 {item.Id}，将保留原版本并切换到私有库中的 {part.ManufacturerPartNumber}。")) return false;
            if (prior.LibraryRevision==null)
            {
                if (prior.PreviewScene==null || !provider.HasLocalFiles(prior))
                    throw new InvalidDataException("现有器件的源文件不完整，无法备份原版本。请先检查该器件。");
                var original=await Task.Run(()=>provider.SnapshotAsync(prior,token),token);
                await db.CommitVersionAsync(original,token);
            }
        }
        CheckLibraryIdle();
        await db.CommitVersionAsync(part,token);
        await db.RecordPackageAsync(part,item,token);
        InvalidateVersion(provider,item.Id);
        return true;
    }

    private void InvalidateVersion(JlcEdaOnlineProvider provider,string id)
    {
        provider.Forget(id);
        IncludeLibraryIds([id]);
        if (Recent(id) is {} recent) RecentParts.Remove(recent);
        if (SelectedComponent?.SourcePartId==id || IsLocal) ResetSearch();
    }

    internal async Task<string> RestorePrivateFilesAsync(PrivateItem item,byte[] content,CancellationToken token)
    {
        item.Verify(content);
        var root=Path.Combine(_paths.Root,"library","PrivateFiles");
        var paths=await Task.Run(()=>PortableLibrary.UnpackFilesAsync(content,root,token),token);
        var libs=paths.Where(p=>Path.GetExtension(p).ToLowerInvariant() is ".olb" or ".schlib" or ".pcblib").ToArray();
        var folder=Path.GetDirectoryName(paths[0])!;
        var hasPatterns=paths.Any(p=>Path.GetExtension(p).ToLowerInvariant() is ".dra" or ".psm");
        var next=BuildCurrentSettings() with
        {
            LinkedLibraries=LinkedLibraries.Concat(libs).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            ManualLibraryPaths=ManualPaths(hasPatterns ? libs.Append(folder) : libs)
        };
        if (hasPatterns)
        {
            var links=libs.Where(l=>l.EndsWith(".olb",StringComparison.OrdinalIgnoreCase)).ToArray();
            if (!CadenceFolders.Any(f=>string.Equals(f.Path,folder,StringComparison.OrdinalIgnoreCase)))
                next=next with { CadenceFolders=[.. CadenceFolders, new(folder,links)] };
        }
        await _settingsStore.SaveAsync(next);
        _settings=next;
        return libs.FirstOrDefault(l=>!l.EndsWith(".pcblib",StringComparison.OrdinalIgnoreCase)) ?? libs.FirstOrDefault() ?? folder;
    }
}
