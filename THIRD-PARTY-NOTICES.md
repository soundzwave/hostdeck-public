# Third-party notices

Hostdeck is MIT-licensed (see [LICENSE](LICENSE)). It includes or depends on the following components,
each under its own license.

## Bundled into the app (web/)

| Component | License | Notes |
| --- | --- | --- |
| [xterm.js](https://github.com/xtermjs/xterm.js) with addon-fit, addon-search and addon-web-links | MIT | Full text: [web/xterm.LICENSE.txt](web/xterm.LICENSE.txt) |
| [noVNC](https://github.com/novnc/noVNC) 1.7 (bundled as `web/novnc.js`) | MPL-2.0 (core), with MIT/BSD parts such as pako | Full text and the per-file list: [web/novnc.LICENSE.txt](web/novnc.LICENSE.txt). Source: https://github.com/novnc/noVNC. Changes to noVNC files themselves must be published under the MPL-2.0. |

## Device and OS icons

- [Lucide](https://lucide.dev/) supplies the generic network and server SVGs. [License](web/platforms/lucide-license.txt).
- [Simple Icons](https://simpleicons.org/) supplies the monochrome brand SVGs. [CC0 collection license](web/platforms/simple-icons-license.txt). The [Debian Open Use Logo](https://www.debian.org/logos/) is used under [CC BY-SA 3.0](https://creativecommons.org/licenses/by-sa/3.0/) and the Rocky Linux icon under [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/), as recorded in [the icon metadata](https://github.com/simple-icons/simple-icons/blob/develop/data/simple-icons.json). The Linux icon depicts Tux, created by Larry Ewing using GIMP.
- [Devicon](https://github.com/devicons/devicon) supplies the Windows SVG. [MIT license](web/platforms/devicon-license.txt).
- The [HPE Aruba Networking wordmark](https://commons.wikimedia.org/wiki/File:Hpe-aruba-networking-logo.svg) is from Wikimedia Commons and is marked there as a public-domain text logo.
- Brand marks identify the device or operating system in a Hostdeck session. They belong to their respective owners and do not imply endorsement. Brands without bundled artwork use a generic icon and a text label.

## NuGet packages

| Package | License |
| --- | --- |
| [SSH.NET](https://github.com/sshnet/SSH.NET) | MIT, Copyright © Renci |
| [Microsoft.Web.WebView2](https://www.nuget.org/packages/Microsoft.Web.WebView2) | BSD-3-Clause style license, Copyright © Microsoft Corporation (LICENSE.txt in the package) |
| [System.IO.Ports](https://www.nuget.org/packages/System.IO.Ports) | MIT, Copyright © Microsoft Corporation |
| Microsoft.Windows.SDK.NET (Windows SDK projection, via the target framework) | MIT |

## Used at run time, not redistributed

- Microsoft Edge WebView2 Runtime, part of Windows 10/11.
- Remote Desktop ActiveX control (mstscax.dll), part of Windows.
- WinBox by MikroTik — Hostdeck starts the user's own copy; it is not included.

## Build tools only

- [WiX Toolset](https://wixtoolset.org/) 5 (MS-RL) builds the MSI installer (its standard setup dialogs are part of the MSI).
- [xUnit.net](https://xunit.net/) (Apache-2.0) and Microsoft.NET.Test.Sdk (MIT) run the tests in tests/; they are not part of the app.

MikroTik, RouterOS and WinBox are trademarks of their owner; Hostdeck is not affiliated with MikroTik.
