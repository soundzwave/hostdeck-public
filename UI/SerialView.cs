using System.IO.Ports;
using System.Text.RegularExpressions;

namespace Hostdeck.UI;

/// <summary>Console cable on a COM port in a terminal tab.</summary>
sealed partial class SerialView : TerminalView
{
    public static readonly int[] BaudRates = [1200, 2400, 4800, 9600, 19200, 38400, 57600, 115200, 230400, 460800, 921600];

    readonly Device device;
    SerialPort? port;
    Task writes = Task.CompletedTask;

    public override Device? Device => device;
    public Device Host => device;
    public override string Title => device.Title;
    protected override string EndedMessage => Lang.T("{0} closed. Press Enter to reopen.", device.Host);

    public SerialView(Device device, AppData data) : base(data) => this.device = device;

    /// <summary>"9600 8N1", plus flow control when there is one.</summary>
    public static string Describe(Device d) =>
        $"{d.BaudRate} {d.SerialFormat}" + d.FlowControl switch
        {
            SerialFlow.XonXoff => ", XON/XOFF",
            SerialFlow.RtsCts => ", RTS/CTS",
            _ => "",
        };

    protected override void Start() => _ = OpenAsync();

    async Task OpenAsync()
    {
        await StopAsync();
        var session = BeginSession();
        SetState(TabState.Starting);
        Info(Lang.T("Opening {0}: {1}…", device.Host, Describe(device)));

        SerialPort? p = null;
        try
        {
            p = Create(device);
            await Task.Run(p.Open); // a Bluetooth port can take seconds to connect
            if (!IsCurrent(session))
            {
                p.Dispose();
                return;
            }
            port = p;
            SetState(TabState.Connected);
            Info(Lang.T("{0} is open. Baud rate and Break are in the tab menu.", device.Host));
            StartReader(p.BaseStream, session, "serial " + device.Host);
        }
        catch (Exception ex)
        {
            try { p?.Dispose(); } catch { }
            if (!IsCurrent(session)) return;
            var present = SerialPort.GetPortNames().Contains(device.Host, StringComparer.OrdinalIgnoreCase);
            Info(ex switch
            {
                UnauthorizedAccessException => Lang.T("{0} is in use by another program (PuTTY, MobaXterm, another tab).", device.Host),
                IOException when !present => Lang.T("There is no port {0}: the cable is unplugged or has a different number.", device.Host),
                _ => Lang.T("Could not open {0}: {1}", device.Host, ex.Message),
            }, "error");
            Info(Lang.T("Press Enter to retry."));
            SetState(TabState.Closed);
        }
    }

    [GeneratedRegex(@"^([5-8])([NEOMS])(1|1\.5|2)$", RegexOptions.IgnoreCase)]
    private static partial Regex FormatPattern();

    static SerialPort Create(Device d)
    {
        int dataBits = 8;
        Parity parity = Parity.None;
        StopBits stopBits = StopBits.One;
        if (FormatPattern().Match(d.SerialFormat.Trim()) is { Success: true } m)
        {
            dataBits = m.Groups[1].Value[0] - '0';
            parity = char.ToUpperInvariant(m.Groups[2].Value[0]) switch
            {
                'E' => Parity.Even,
                'O' => Parity.Odd,
                'M' => Parity.Mark,
                'S' => Parity.Space,
                _ => Parity.None,
            };
            stopBits = m.Groups[3].Value switch { "2" => StopBits.Two, "1.5" => StopBits.OnePointFive, _ => StopBits.One };
        }
        var p = new SerialPort(d.Host.ToUpperInvariant(), d.BaudRate > 0 ? d.BaudRate : 9600, parity, dataBits, stopBits)
        {
            Handshake = d.FlowControl switch
            {
                SerialFlow.XonXoff => Handshake.XOnXOff,
                SerialFlow.RtsCts => Handshake.RequestToSend,
                _ => Handshake.None,
            },
            DtrEnable = true,
            WriteTimeout = 3000,
        };
        // Like PuTTY: DTR and RTS on; with RTS/CTS the driver drives RTS itself.
        if (d.FlowControl != SerialFlow.RtsCts) p.RtsEnable = true;
        return p;
    }

    /// <summary>Changes the speed of the open port at once; a saved host remembers it.</summary>
    public void SetBaudRate(int baud)
    {
        device.BaudRate = baud;
        if (Data.Devices.Contains(device)) Store.Save();
        try
        {
            if (port is { IsOpen: true } p) p.BaudRate = baud;
            Info($"{device.Host}: {Describe(device)}");
        }
        catch (Exception ex)
        {
            Info(Lang.T("Baud rate {0} was not accepted: {1}", baud, ex.Message), "error");
        }
    }

    /// <summary>Serial break (~300 ms): ROMMON on Cisco, password recovery and the like.</summary>
    public async void SendBreak()
    {
        if (port is not { IsOpen: true } p) return;
        try
        {
            p.BreakState = true;
            await Task.Delay(300);
            p.BreakState = false;
        }
        catch (Exception ex)
        {
            Info(Lang.T("Break was not sent: {0}", ex.Message), "error");
        }
    }

    protected override void Write(byte[] bytes)
    {
        var p = port;
        if (p == null) return;
        writes = writes.ContinueWith(_ =>
        {
            try { p.BaseStream.Write(bytes); } catch { }
        }, TaskScheduler.Default);
    }

    protected override void ResizeTerminal(uint cols, uint rows) { } // a serial line has no window size

    protected override Task StopAsync()
    {
        EndSessions();
        var p = port;
        port = null;
        return p == null ? Task.CompletedTask : Task.Run(() =>
        {
            try { p.Dispose(); } catch { }
        });
    }
}
