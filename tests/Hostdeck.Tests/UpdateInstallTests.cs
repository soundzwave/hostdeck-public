using System.Diagnostics;
using System.Text;
using Hostdeck.Update;
using Xunit;

namespace Hostdeck.Tests;

public sealed class UpdateInstallTests
{
    [Theory]
    [InlineData(0, 0, "RESTART")]
    [InlineData(1602, 1602, "Error|The update was not installed: Windows Installer returned code 1602.")]
    [InlineData(1603, 1603, "Error|The update was not installed: Windows Installer returned code 1603.")]
    [InlineData(1641, 1641, "")]
    [InlineData(3010, 3010, "Information|Restart Windows to finish installing the Hostdeck update.")]
    [InlineData(-1, 1, "Error|Could not start Windows Installer. launch failed")]
    public async Task InstallerOutcomeControlsRelaunchAndMessage(int installerCode, int scriptCode, string expectedMessage)
    {
        const string package = @"C:\Test Folder\Hostdeck's update.msi";
        const string executable = @"C:\Test [Folder]\Hostdeck.exe";
        var commands = $$"""
            function Wait-Process {
                [CmdletBinding()] param([int]$Id)
                if ($Id -ne 42) { throw 'Unexpected process ID' }
                $script:waited = $true
            }
            function Start-Process {
                [CmdletBinding()] param([string]$FilePath, [string]$ArgumentList, [switch]$Wait, [switch]$PassThru)
                if ($FilePath -eq 'msiexec.exe') {
                    if (-not ($script:waited -and $Wait -and $PassThru)) { throw 'Expected to wait for the installer exit code' }
                    if ($ArgumentList -ne '/i "C:\Test Folder\Hostdeck''s update.msi" /passive /norestart') { throw 'Incorrect MSI arguments' }
                    if ({{installerCode}} -eq -1) { throw 'launch failed' }
                    return [pscustomobject]@{ ExitCode = {{installerCode}} }
                }
                if ($FilePath -ne 'C:\Test [Folder]\Hostdeck.exe') { throw 'Unexpected executable' }
                'RESTART'
            }
            function Test-Path {
                param([string]$LiteralPath)
                if ($LiteralPath -ne 'C:\Test [Folder]\Hostdeck.exe') { throw 'Incorrect relaunch path' }
                return $true
            }
            function Show-UpdateMessage($message, $icon) {
                "$icon|$message"
            }
            """;
        var script = commands + "\n" + Updater.BuildInstallScript(package, executable, 42);
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await process.WaitForExitAsync(timeout.Token);

        Assert.Empty(await stderr);
        Assert.Equal(expectedMessage, (await stdout).Trim());
        Assert.Equal(scriptCode, process.ExitCode);
    }
}
