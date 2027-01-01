using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace Lcsc2Ad.App;

// Delegate browser authorization and the loopback callback to Git for Windows.
// This one-shot helper never uses the user's saved Git accounts.
internal static class GitHubBrowserLogin
{
    private static string ManagerPath()
    {
        string?[] roots =
        [
            Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\GitForWindows","InstallPath",null) as string,
            Registry.GetValue(@"HKEY_CURRENT_USER\SOFTWARE\GitForWindows","InstallPath",null) as string,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"Git"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs","Git")
        ];
        foreach (var root in roots)
        {
            if (string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(root)) continue;
            foreach (var arch in new[]{"mingw64","mingw32","clangarm64"})
            {
                var path=Path.Combine(root,arch,"bin","git-credential-manager.exe");
                if (File.Exists(path)) return path;
            }
        }
        throw new InvalidOperationException("网页登录需要 Git for Windows 中的 Git Credential Manager，也可以使用访问令牌。");
    }

    internal static async Task<string> SignInAsync(CancellationToken token)
    {
        var path=ManagerPath();
        var start=new ProcessStartInfo(path,"get")
        {
            WorkingDirectory=Path.GetDirectoryName(path)!,
            UseShellExecute=false, CreateNoWindow=true,
            RedirectStandardInput=true, RedirectStandardOutput=true, RedirectStandardError=true
        };
        // Only a fresh browser grant for github.com is accepted. Never fall
        // back to cached accounts, credential prompts or a device passcode.
        start.Environment["GCM_PROVIDER"]="github";
        start.Environment["GCM_GITHUB_AUTHMODES"]="browser";
        start.Environment["GCM_INTERACTIVE"]="true";
        start.Environment["GCM_CREDENTIAL_STORE"]="none";
        start.Environment["GCM_NAMESPACE"]="CRDITO";
        start.Environment["GCM_TRACE"]="0";
        start.Environment["GCM_TRACE_SECRETS"]="0";
        token.ThrowIfCancellationRequested();
        using var login=Process.Start(start) ?? throw new InvalidOperationException("未能启动 GitHub 网页登录。");
        try
        {
            var output=login.StandardOutput.ReadToEndAsync(token);
            // Helper diagnostics may contain account details. Do not relay or log them.
            var drain=login.StandardError.BaseStream.CopyToAsync(Stream.Null,token);
            await login.StandardInput.WriteAsync("protocol=https\nhost=github.com\n\n".AsMemory(),token);
            login.StandardInput.Close();
            await login.WaitForExitAsync(token);
            await drain;
            var response=await output;
            if (login.ExitCode==0)
            {
                foreach(var line in response.Split('\n'))
                    if (line.StartsWith("password=",StringComparison.Ordinal) && line[9..].Trim() is { Length: > 0 } grant)
                        return grant;
            }
            throw new InvalidOperationException("GitHub 未完成授权，请重新登录。");
        }
        finally
        {
            // Never terminate the browser opened by the helper.
            if (!login.HasExited)
                try { login.Kill(); } catch (InvalidOperationException) { }
        }
    }
}
