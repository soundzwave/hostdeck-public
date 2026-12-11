using System.Globalization;
using System.Text;
using Microsoft.Win32;

namespace Hostdeck.Import;

sealed record MobaSession(string Name, string Folder, Protocol Protocol, string Host, int Port, string User, string KeyFile);

/// <summary>Sessions from MobaXterm.ini or an exported .mxtsessions file.</summary>
static class MobaXterm
{
    // The first field of a session is its type, in the order of MobaXterm's "New session" dialog:
    // 0 SSH, 1 Telnet, 2 Rsh, 3 Xdmcp, 4 RDP, 5 VNC, 6 FTP, 7 SFTP, 8 Serial, 9 File, 10 Shell, …
    const int FieldType = 0, FieldHost = 1, FieldPort = 2, FieldUser = 3, FieldSshKey = 14;

    public static string? DefaultFile()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string[] candidates =
        [
            Path.Combine(appData, "MobaXterm", "MobaXterm.ini"),
            Path.Combine(docs, "MobaXterm", "MobaXterm.ini"),
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>Supported sessions (SSH, Telnet, RDP, VNC) and the number of skipped other types.</summary>
    public static (List<MobaSession> Sessions, int Skipped) Read(string path)
    {
        var credentials = CredentialUsers();
        var sessions = new List<MobaSession>();
        var skipped = 0;
        string? section = null;
        var folder = "";

        foreach (var raw in ReadText(path).Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1];
                folder = "";
                continue;
            }
            if (section == null || !section.StartsWith("Bookmarks", StringComparison.OrdinalIgnoreCase)) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var name = line[..eq];
            var value = line[(eq + 1)..];
            if (name == "SubRep")
            {
                folder = value.Replace('\\', '/');
                continue;
            }
            if (name == "ImgNum") continue;

            // name=#<icon>#<type>%<host>%<port>%<user>%…#<terminal settings>#…
            var parts = value.Split('#');
            if (parts.Length < 3) continue;
            var f = parts[2].Split('%');
            if (f.Length <= FieldUser || !int.TryParse(f[FieldType], out var type)) continue;
            var protocol = type switch
            {
                0 => Protocol.Ssh,
                1 => Protocol.Telnet,
                4 => Protocol.Rdp,
                5 => Protocol.Vnc,
                _ => Protocol.Auto,
            };
            if (protocol == Protocol.Auto || f[FieldHost].Trim().Length == 0)
            {
                skipped++;
                continue;
            }
            int.TryParse(f[FieldPort], out var port);
            var user = f[FieldUser].Trim();
            // "[name]" refers to a credential saved in MobaXterm; only its user name is readable without the master password.
            if (user.StartsWith('[') && user.EndsWith(']')) user = credentials.GetValueOrDefault(user[1..^1]) ?? "";
            var key = protocol == Protocol.Ssh && f.Length > FieldSshKey ? KeyPath(f[FieldSshKey]) : "";
            sessions.Add(new MobaSession(name.Trim(), folder, protocol, f[FieldHost].Trim(), port, user, key));
        }
        return (sessions, skipped);
    }

    /// <summary>Credential name → user name from HKCU\Software\Mobatek\MobaXterm\C ("user:encrypted password").</summary>
    internal static Dictionary<string, string> CredentialUsers()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Mobatek\MobaXterm\C");
            if (key == null) return result;
            foreach (var name in key.GetValueNames())
                if (key.GetValue(name) is string v && v.IndexOf(':') is var colon and > 0)
                    result[name] = v[..colon];
        }
        catch { }
        return result;
    }

    /// <summary>MobaXterm writes key paths with its own placeholders; keep the key only if the file exists.</summary>
    static string KeyPath(string raw)
    {
        if (raw.Length == 0 || !(raw.Contains('\\') || raw.Contains('/'))) return "";
        var path = raw
            .Replace("_ProfileDir_", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
            .Replace("_MyDocuments_", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments))
            .Replace("_CurrentDrive_", Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\') ?? "C:");
        return File.Exists(path) ? path : "";
    }

    /// <summary>MobaXterm writes UTF-8 or the ANSI code page depending on version.</summary>
    static string ReadText(string path)
    {
        var bytes = File.ReadAllBytes(path);
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes).TrimStart('﻿');
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage).GetString(bytes);
        }
    }
}
