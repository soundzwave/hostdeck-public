using System.Diagnostics;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Hostdeck.UI;

/// <summary>WebView2 set up for the app's own pages (terminal, VNC), served from embedded resources.</summary>
static class WebPage
{
    const string Origin = "https://hostdeck.local/";
    static Task<CoreWebView2Environment>? environment;

    /// <summary>
    /// Loads <paramref name="page"/> into <paramref name="web"/>. Returns false and shows the reason in
    /// <paramref name="owner"/> when WebView2 is not available.
    /// </summary>
    public static async Task<bool> InitAsync(WebView2 web, Control owner, string page,
        EventHandler<CoreWebView2WebMessageReceivedEventArgs> onMessage, Action onCrash)
    {
        try
        {
            await web.EnsureCoreWebView2Async(await EnvironmentAsync());
        }
        catch (Exception ex)
        {
            owner.Controls.Remove(web);
            owner.Controls.Add(new Label
            {
                Dock = DockStyle.Fill,
                ForeColor = Theme.Text,
                TextAlign = ContentAlignment.MiddleCenter,
                Text = Lang.T("WebView2 could not start (Microsoft Edge WebView2 Runtime is required).") + "\n\n" + ex.Message,
            });
            return false;
        }

        var core = web.CoreWebView2;
        var s = core.Settings;
        s.AreDefaultContextMenusEnabled = false;
        s.AreBrowserAcceleratorKeysEnabled = false;
        s.AreDevToolsEnabled = Debugger.IsAttached;
        s.IsStatusBarEnabled = false;
        s.IsZoomControlEnabled = false;
        s.IsBuiltInErrorPageEnabled = false;
        s.IsPasswordAutosaveEnabled = false;
        s.IsGeneralAutofillEnabled = false;
        s.IsSwipeNavigationEnabled = false;

        core.AddWebResourceRequestedFilter(Origin + "*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += ServeAsset;
        core.WebMessageReceived += onMessage;
        core.NavigationStarting += (_, a) => a.Cancel = !a.Uri.StartsWith(Origin, StringComparison.Ordinal);
        core.NewWindowRequested += (_, a) =>
        {
            a.Handled = true;
            OpenUrl(a.Uri);
        };
        core.ProcessFailed += (_, a) =>
        {
            if (a.ProcessFailedKind is CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
            {
                onCrash();
                core.Reload();
            }
        };
        core.Navigate(Origin + page);
        return true;
    }

    /// <summary>One WebView2 environment (browser process, data folder) for every page of the app.</summary>
    public static Task<CoreWebView2Environment> EnvironmentAsync() =>
        environment ??= CoreWebView2Environment.CreateAsync(null, Path.Combine(Store.LocalDir, "WebView2"));

    static void ServeAsset(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var core = (CoreWebView2)sender!;
        var name = new Uri(e.Request.Uri).AbsolutePath.TrimStart('/');
        if (name.StartsWith("bg/", StringComparison.Ordinal))
        {
            e.Response = Backgrounds.Open(name[3..]) is { } picture
                ? core.Environment.CreateWebResourceResponse(picture.Stream, 200, "OK", "Content-Type: " + picture.Mime)
                : core.Environment.CreateWebResourceResponse(null, 404, "Not Found", "");
            return;
        }
        var stream =name == "lang.js" ? LangScript() : typeof(WebPage).Assembly.GetManifestResourceStream("web/" + name);
        if (stream == null)
        {
            e.Response = core.Environment.CreateWebResourceResponse(null, 404, "Not Found", "");
            return;
        }
        var mime = Path.GetExtension(name) switch
        {
            ".html" => "text/html; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".svg" => "image/svg+xml",
            _ => "application/octet-stream",
        };
        e.Response = core.Environment.CreateWebResourceResponse(stream, 200, "OK", "Content-Type: " + mime);
    }

    /// <summary>
    /// lang.js, generated: the translation table and t() / p() / applyLang() for the pages — the same rules as
    /// <see cref="Lang.T"/> and <see cref="Lang.P"/>. Every page loads it before its own scripts.
    /// </summary>
    static Stream LangScript()
    {
        var script = $$"""
            'use strict';
            const LANG = {{JsonSerializer.Serialize(Lang.Code)}};
            const LANG_TABLE = {{JsonSerializer.Serialize(Lang.Table)}};
            /** Translation of an English string; {0}, {1}… are replaced by the arguments. */
            function t(en, ...args) {
              const s = Object.prototype.hasOwnProperty.call(LANG_TABLE, en) ? LANG_TABLE[en] : en;
              return args.length ? s.replace(/\{(\d+)\}/g, (m, i) => (args[+i] ?? m)) : s;
            }
            /** A count with its word: forms are "{0} host|{0} hosts" (Russian has one|few|many). */
            function p(n, forms) {
              const all = t(forms).split('|');
              let i;
              if (LANG === 'ru' && all.length >= 3) {
                const m10 = n % 10, m100 = n % 100;
                i = m10 === 1 && m100 !== 11 ? 0 : m10 >= 2 && m10 <= 4 && (m100 < 10 || m100 >= 20) ? 1 : 2;
              } else i = n === 1 ? 0 : all.length - 1;
              return all[Math.min(i, all.length - 1)].replace(/\{0\}/g, n);
            }
            /** Static markup: data-t (text), data-t-title, data-t-placeholder hold the English originals. */
            function applyLang(root = document) {
              if (LANG === 'en') return;
              for (const el of root.querySelectorAll('[data-t]')) el.textContent = t(el.dataset.t);
              for (const el of root.querySelectorAll('[data-t-title]')) el.title = t(el.dataset.tTitle);
              for (const el of root.querySelectorAll('[data-t-placeholder]')) el.placeholder = t(el.dataset.tPlaceholder);
            }
            document.documentElement.lang = LANG;
            if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', () => applyLang());
            else applyLang();
            """;
        return new MemoryStream(System.Text.Encoding.UTF8.GetBytes(script));
    }

    public static void Post(WebView2 web, object message)
    {
        if (web.IsDisposed || web.CoreWebView2 == null) return;
        web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));
    }

    public static void OpenUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    public static void Copy(string text)
    {
        if (text.Length == 0) return;
        try { Clipboard.SetText(text); } catch { }
    }

    public static string ClipboardText()
    {
        try { return Clipboard.ContainsText() ? Clipboard.GetText() : ""; } catch { return ""; }
    }
}
