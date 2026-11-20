# Third-party notices

Hostdeck is MIT-licensed (see [LICENSE](LICENSE)). It includes or depends on the following components,
each under its own license.

## Bundled into the app (web/)

| Component | License | Notes |
| --- | --- | --- |
| [xterm.js](https://github.com/xtermjs/xterm.js) with addon-fit, addon-search and addon-web-links | MIT | Full text: [web/xterm.LICENSE.txt](web/xterm.LICENSE.txt) |
| [noVNC](https://github.com/novnc/noVNC) 1.7 (bundled as `web/novnc.js`) | MPL-2.0 (core), with MIT/BSD parts such as pako | Full text and the per-file list: [web/novnc.LICENSE.txt](web/novnc.LICENSE.txt). Source: https://github.com/novnc/noVNC. Changes to noVNC files themselves must be published under the MPL-2.0. |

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

## Linux runtime dependencies (not bundled)

The Linux frontend uses distribution packages: GTK4 and PyGObject (LGPL-2.1-or-later),
WebKitGTK (LGPL/BSD, see the distribution copyright file), Paramiko (LGPL-2.1),
cryptography (Apache-2.0 or BSD-3-Clause), and pySerial (BSD-3-Clause).
Their shared libraries and Python packages are installed by APT, not included in the Hostdeck package.

## Windows build tools

- [WiX Toolset](https://wixtoolset.org/) 5 (MS-RL) builds the MSI installer (its standard setup dialogs are part of the MSI).

MikroTik, RouterOS and WinBox are trademarks of their owner; Hostdeck is not affiliated with MikroTik.
