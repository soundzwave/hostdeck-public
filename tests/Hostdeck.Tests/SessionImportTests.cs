using System.Text;
using Hostdeck.Import;
using Xunit;

namespace Hostdeck.Tests;

/// <summary>Import from PuTTY (.reg export of its sessions) and Remote Desktop Manager (.rdm export, local Connections.db).</summary>
public sealed class SessionImportTests
{
    readonly string dir = Path.Combine(TestHome.Dir, "import-" + Guid.NewGuid().ToString("N")[..8]);

    public SessionImportTests() => Directory.CreateDirectory(dir);

    string FilePath(string name) => Path.Combine(dir, name);

    const string Sessions = @"HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions";

    [Fact]
    public void PuttyRegExportGivesSshTelnetAndSerialSessions()
    {
        var key = FilePath("id.ppk");
        File.WriteAllText(key, "PuTTY-User-Key-File-3: ssh-ed25519");
        var reg = $"""
            Windows Registry Editor Version 5.00

            [{Sessions}]

            [{Sessions}\Default%20Settings]
            "HostName"=""
            "Protocol"="ssh"

            [{Sessions}\core%20sw]
            "Present"=dword:00000001
            "HostName"="admin@10.0.0.2"
            "PortNumber"=dword:00000016
            "Protocol"="ssh"
            "WinTitle"="say \"hi\""
            "PublicKeyFile"="{key.Replace(@"\", @"\\")}"
            "Colour0"="187,187,187"
            "Blob"=hex:01,02,\
              03,04

            [{Sessions}\edge]
            "HostName"="10.0.0.3"
            "PortNumber"=dword:00000917
            "Protocol"="telnet"
            "UserName"="oper"

            [{Sessions}\console]
            "Protocol"="serial"
            "SerialLine"="COM3"
            "SerialSpeed"=dword:0001c200
            "SerialDataBits"=dword:00000007
            "SerialParity"=dword:00000002
            "SerialStopHalfbits"=dword:00000004
            "SerialFlowControl"=dword:00000002

            [{Sessions}\raw%20one]
            "HostName"="10.0.0.4"
            "Protocol"="raw"

            [{Sessions}\gone]
            "HostName"="10.0.0.5"
            "PublicKeyFile"="C:\\no\\such\\key.ppk"

            [-{Sessions}\deleted]

            [{Sessions}\core%20sw\nested]
            "HostName"="10.0.0.6"
            """;
        // reg export and regedit write UTF-16 with a BOM.
        File.WriteAllText(FilePath("putty.reg"), reg, Encoding.Unicode);

        var (hosts, skipped) = Putty.ReadFile(FilePath("putty.reg"));

        Assert.Equal(1, skipped); // raw
        Assert.Equal(["core sw", "edge", "console", "gone"], hosts.Select(h => h.Title));
        Assert.All(hosts, h => Assert.Equal("PuTTY", h.Group));
        Assert.All(hosts, h => Assert.Equal(DeviceKind.Other, h.Kind));

        var ssh = hosts[0];
        Assert.Equal((Protocol.Ssh, "10.0.0.2", 22, "admin", key, "putty:core sw"), (ssh.Protocol, ssh.Host, ssh.SshPort, ssh.User, ssh.KeyFile, ssh.Origin));

        var telnet = hosts[1];
        Assert.Equal((Protocol.Telnet, "10.0.0.3", 2327, "oper"), (telnet.Protocol, telnet.Host, telnet.TelnetPort, telnet.User));

        var serial = hosts[2];
        Assert.Equal((Protocol.Serial, "COM3", 115200, "7E2", SerialFlow.RtsCts), (serial.Protocol, serial.Host, serial.BaudRate, serial.SerialFormat, serial.FlowControl));

        // A key that is not on this computer is left out; the name equal to the session name stays as the title.
        Assert.Equal(("10.0.0.5", ""), (hosts[3].Host, hosts[3].KeyFile));
    }

    [Fact]
    public void PuttySerialDefaultsMatchPutty()
    {
        var d = Putty.ToDevice("COM7", new Dictionary<string, object> { ["Protocol"] = "serial", ["SerialLine"] = @"\\.\com7" })!;

        Assert.Equal(("COM7", "", 9600, "8N1", SerialFlow.XonXoff), (d.Host, d.Name, d.BaudRate, d.SerialFormat, d.FlowControl));
    }

    [Theory]
    [InlineData("core%20sw", "core sw")]
    [InlineData("%2Ehidden", ".hidden")]
    [InlineData("50%25%20off", "50% off")]
    [InlineData("a%5Cb%2A%3F", @"a\b*?")]
    [InlineData("plain", "plain")]
    [InlineData("bad%2", "bad%2")]
    public void PuttySessionNamesAreUnescaped(string key, string name) => Assert.Equal(name, Putty.Unescape(key));

    static string Entry(string type, string body, string? group = null, string? id = null) => $"""
          <Connection>
            <ConnectionType>{type}</ConnectionType>
            {(group != null ? $"<Group>{group}</Group>" : "")}
            <ID>{id ?? Guid.NewGuid().ToString()}</ID>
            {body}
          </Connection>
        """;

    [Fact]
    public void RdmExportGivesSshRdpWinBoxAndWebEntries()
    {
        var xml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <ArrayOfConnection>
            {Entry("Group", "<Name>Свичи</Name>", group: @"Офис\Свичи")}
            {Entry("SSHShell", "<Name>core-sw</Name><Terminal><Host>10.1.0.1</Host><HostPort>2222</HostPort><Username>[hostdeck-test-no-such-credential]</Username></Terminal>",
                group: @"Офис\Свичи", id: "11111111-1111-1111-1111-111111111111")}
            {Entry("SSHShell", "<Name>10.1.0.2</Name><Terminal><Host>10.1.0.2</Host><HostPort>22</HostPort><Username>admin</Username></Terminal>")}
            {Entry("RDPConfigured", "<Name>dc1</Name><Url>10.1.0.5:3390</Url><RDP><GatewayHostname>-1</GatewayHostname><UserName>Administrator</UserName></RDP>")}
            {Entry("AddOn", "<ConnectionSubType>59c4de6b-864c-4dbc-8183-489f40233004</ConnectionSubType><Name>core (10.1.0.1)</Name><Description>core router</Description>" +
                            "<AddOn><Host>10.1.0.1</Host><UserName>admin</UserName><SafePassword>c2VjcmV0</SafePassword></AddOn>", group: "Офис")}
            {Entry("AddOn", "<ConnectionSubType>00000000-0000-0000-0000-000000000000</ConnectionSubType><Name>other add-on</Name><AddOn><Host>10.1.0.8</Host></AddOn>")}
            {Entry("WebBrowser", "<Name>fw</Name><Url>https://10.1.0.9:8443/login</Url>")}
            {Entry("Credential", "<Name>shared admin</Name>")}
            {Entry("AddOn", "<ConnectionSubType>59c4de6b-864c-4dbc-8183-489f40233004</ConnectionSubType><SharedTemplate>true</SharedTemplate>" +
                            "<TemplateName>Winbox-Template</TemplateName><AddOn><Host>127.0.0.1</Host></AddOn>")}
            {Entry("Document", "<Name>runbook.pdf</Name>")}
            </ArrayOfConnection>
            """;
        File.WriteAllText(FilePath("export.rdm"), xml);

        var (hosts, skipped) = RemoteDesktopManager.Read(FilePath("export.rdm"));

        Assert.Equal(2, skipped); // the other add-on and the document; folders, credentials and templates are not sessions
        Assert.Equal(5, hosts.Count);

        var ssh = hosts[0];
        Assert.Equal((Protocol.Ssh, "10.1.0.1", 2222, "core-sw", "Офис/Свичи", "rdm:11111111-1111-1111-1111-111111111111"),
            (ssh.Protocol, ssh.Host, ssh.SshPort, ssh.Name, ssh.Group, ssh.Origin));
        // "[name]" refers to a MobaXterm credential; one that is not here leaves the login to the default credential.
        Assert.Equal("", ssh.User);

        // A name that is just the address is not kept; no folder → the "Remote Desktop Manager" group.
        Assert.Equal(("", "admin", "Remote Desktop Manager"), (hosts[1].Name, hosts[1].User, hosts[1].Group));

        var rdp = hosts[2];
        Assert.Equal((Protocol.Rdp, DeviceKind.Windows, "10.1.0.5", 3390, "Administrator"), (rdp.Protocol, rdp.Kind, rdp.Host, rdp.RdpPort, rdp.User));

        var winbox = hosts[3];
        Assert.Equal((Protocol.WinBox, DeviceKind.MikroTik, "10.1.0.1", 8291, "admin", "Офис", "core router", false),
            (winbox.Protocol, winbox.Kind, winbox.Host, winbox.WinBoxPort, winbox.User, winbox.Group, winbox.Notes, winbox.HasPassword));

        var web = hosts[4];
        Assert.Equal((Protocol.Web, "10.1.0.9", 8443, "fw"), (web.Protocol, web.Host, web.WebPort, web.Name));
    }

    [Fact]
    public void RdmLocalDataSourceIsReadFromSqlite()
    {
        var db = FilePath("Connections.db");
        string Row(string type, string data) => $"INSERT INTO Connections (ID, DATA, ConnectionType) VALUES ('{Guid.NewGuid()}', '{data.Replace("'", "''")}', {type});";
        Sqlite.Execute(db, "CREATE TABLE Connections (ID guid NOT NULL, DATA TEXT, ConnectionType int);" +
            Row("92", "<?xml version=\"1.0\" encoding=\"utf-8\"?><Connection><ConnectionType>Root</ConnectionType><Name>[root]</Name></Connection>") +
            Row("77", "<?xml version=\"1.0\" encoding=\"utf-8\"?><Connection><ConnectionType>SSHShell</ConnectionType><Name>srv-backup</Name>" +
                      "<Group>Серверы</Group><Terminal><Host>10.2.0.7</Host><HostPort>22</HostPort><Username>root</Username></Terminal></Connection>") +
            Row("77", "bm90IHhtbA==")); // an entry RDM keeps encrypted

        var (hosts, skipped) = RemoteDesktopManager.Read(db);

        Assert.Equal(0, skipped);
        var h = Assert.Single(hosts);
        Assert.Equal(("srv-backup", "10.2.0.7", "root", "Серверы", Protocol.Ssh), (h.Name, h.Host, h.User, h.Group, h.Protocol));
    }

    [Fact]
    public void CsvFromRussianExcelWithSemicolonsAndQuotes()
    {
        // Excel "CSV UTF-8": a BOM, ";" in a Russian locale, header names in any order and case, an unknown column.
        var csv = "﻿Название;IP-адрес;Порт;Протокол;Логин;Пароль;Папка;Комментарий;Вид;Инвентарный №\r\n" +
                  "core;10.3.0.1;;winbox;admin;s3cret;Офис\\Ядро;\"стойка 2; юнит 14\";;INV-1\r\n" +
                  "sw-1;10.3.0.2;2222;SSH;;;Офис/Свичи;\"строка 1\r\nстрока \"\"2\"\"\";cisco;\r\n" +
                  ";;;;;;;;;\r\n" +
                  "dc1;10.3.0.5;;rdp;Administrator;;;;;\r\n" +
                  "ftp;10.3.0.6;21;ftp;;;;;;\r\n" +
                  "no address;;;ssh;;;;;;\r\n";

        var (hosts, skipped) = Csv.Parse(csv);

        Assert.Equal(2, skipped); // the FTP row and the row without an address; the empty row is not a row
        Assert.Equal(["core", "sw-1", "dc1"], hosts.Select(h => h.Device.Name));

        var core = hosts[0];
        Assert.Equal((Protocol.WinBox, DeviceKind.MikroTik, "10.3.0.1", "admin", "Офис/Ядро", "стойка 2; юнит 14", "s3cret"),
            (core.Device.Protocol, core.Device.Kind, core.Device.Host, core.Device.User, core.Device.Group, core.Device.Notes, core.Password));

        var sw = hosts[1].Device;
        Assert.Equal((Protocol.Ssh, DeviceKind.Cisco, 2222, "Офис/Свичи", "строка 1\r\nстрока \"2\""), (sw.Protocol, sw.Kind, sw.SshPort, sw.Group, sw.Notes));
        Assert.Null(hosts[1].Password);

        var dc = hosts[2].Device;
        Assert.Equal((Protocol.Rdp, DeviceKind.Windows, "Administrator", ""), (dc.Protocol, dc.Kind, dc.User, dc.Group));
    }

    [Fact]
    public void CsvAddressesCarryLoginPortAndProtocol()
    {
        var csv = "host,name,kind\n" +
                  "admin@10.4.0.1:2200,edge,mikrotik\n" +   // a port without a protocol is the SSH port
                  "10.4.0.2:8291,ap,\n" +                   // …unless it is a known one
                  "10.4.0.3:3389,,\n" +
                  "https://10.4.0.4:8443/login,fw,\n" +
                  "ssh://root@10.4.0.5:2022,srv,linux\n" +
                  "com5,console,\n" +
                  "10.4.0.6,10.4.0.6,\n";

        var (hosts, skipped) = Csv.Parse(csv);
        var d = hosts.Select(h => h.Device).ToList();

        Assert.Equal(0, skipped);
        Assert.Equal((Protocol.Auto, DeviceKind.MikroTik, "admin", 2200), (d[0].Protocol, d[0].Kind, d[0].User, d[0].SshPort));
        Assert.Equal((Protocol.WinBox, DeviceKind.MikroTik, 8291), (d[1].Protocol, d[1].Kind, d[1].WinBoxPort));
        Assert.Equal((Protocol.Rdp, DeviceKind.Windows, "10.4.0.3"), (d[2].Protocol, d[2].Kind, d[2].Host));
        Assert.Equal((Protocol.Web, "10.4.0.4", 8443), (d[3].Protocol, d[3].Host, d[3].WebPort));
        Assert.Equal((Protocol.Ssh, DeviceKind.Linux, "root", "10.4.0.5", 2022), (d[4].Protocol, d[4].Kind, d[4].User, d[4].Host, d[4].SshPort));
        Assert.Equal((Protocol.Serial, "COM5"), (d[5].Protocol, d[5].Host));
        Assert.Equal(("", DeviceKind.Other), (d[6].Name, d[6].Kind)); // a name equal to the address is not kept
    }

    [Fact]
    public void CsvWithoutHeaderIsAListOfAddresses()
    {
        var (hosts, _) = Csv.Parse("10.5.0.1\t core-1\n10.5.0.2\n\n");

        Assert.Equal([("10.5.0.1", "core-1"), ("10.5.0.2", "")], hosts.Select(h => (h.Device.Host, h.Device.Name)));
    }

    [Fact]
    public void CsvWithHeaderButNoAddressColumnIsReported()
    {
        File.WriteAllText(FilePath("people.csv"), "name,login\nIvan,ivan\n");

        var ex = Assert.Throws<InvalidDataException>(() => Csv.Read(FilePath("people.csv")));
        Assert.Contains("people.csv", ex.Message);
    }

    [Fact]
    public void CsvFromExcelOnRussianWindowsIsReadOnAnyWindows()
    {
        // Plain "CSV" from Excel on a Russian Windows: Windows-1251, whatever this computer's code page is.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        File.WriteAllBytes(FilePath("excel.csv"), Encoding.GetEncoding(1251).GetBytes("Название;Адрес;Папка\r\nядро;10.6.0.1;Офис\r\n"));

        var d = Assert.Single(Csv.Read(FilePath("excel.csv")).Hosts).Device;

        Assert.Equal(("ядро", "10.6.0.1", "Офис"), (d.Name, d.Host, d.Group));
    }

    [Fact]
    public void CsvInUtf8KeepsItsText() =>
        Assert.Equal("Офис;10.0.0.1", Csv.Decode(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("Офис;10.0.0.1")).ToArray()));

    [Theory]
    [InlineData("a,b;c,d", ',')]
    [InlineData("a;b;\"c,d,e\"", ';')]
    [InlineData("a\tb\tc,d", '\t')]
    [InlineData("single", ',')]
    public void CsvDelimiterIsGuessedFromTheFirstLine(string text, char delimiter) => Assert.Equal(delimiter, Csv.Delimiter(text));

    [Fact]
    public void FileThatIsNotAnRdmExportIsReported()
    {
        File.WriteAllText(FilePath("locked.rdm"), "U2FsdGVkX1+encrypted");

        var ex = Assert.Throws<InvalidDataException>(() => RemoteDesktopManager.Read(FilePath("locked.rdm")));
        Assert.Contains("locked.rdm", ex.Message);
    }
}
