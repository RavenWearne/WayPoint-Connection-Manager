# Third-party notices

WayPoint Connection Manager is distributed with the NuGet packages listed below. Package versions are taken from the locked `src/WayPoint.App/packages.lock.json` graph. The package publisher's copyright metadata is reproduced where present.

| Package | Version | License declared by package | Copyright or author attribution |
| --- | --- | --- | --- |
| Velopack | 1.2.161 | MIT | Velopack Ltd. (nuspec copyright notice) |
| BouncyCastle.Cryptography | 2.7.0 | MIT | The Legion of the Bouncy Castle Inc. |
| Lemutec.RemoteViewing.WPF | 1.2.1 | MIT expression in NuGet metadata; the upstream repository `LICENSE.txt` identifies BSD 2-Clause | NuGet author metadata: James F. Bellinger, Lemutec; its nuspec has no copyright field. The upstream notice below retains its copyright holders. |
| Microsoft.Bcl.Cryptography | 10.0.16 | MIT | © Microsoft Corporation. All rights reserved. |
| Microsoft.Data.SqlClient | 8.0.0 | MIT | © Microsoft Corporation. All rights reserved. |
| Microsoft.Data.SqlClient.Extensions.Abstractions | 8.0.0 | MIT | © Microsoft Corporation. All rights reserved. |
| Microsoft.Data.SqlClient.Internal.Logging | 8.0.0 | MIT | © Microsoft Corporation. All rights reserved. |
| Microsoft.Data.SqlClient.SNI.runtime | 8.0.0 | Microsoft Software License Terms; its package nuspec requires license acceptance | © Microsoft Corporation. All rights reserved. The portable archive includes the package's `LICENSE.txt` verbatim as `Microsoft.Data.SqlClient.SNI.LICENSE.txt`. |
| Microsoft.Extensions.Caching.Abstractions | 10.0.16 | MIT | © Microsoft Corporation. All rights reserved. |
| Microsoft.Extensions.Caching.Memory | 10.0.16 | MIT | © Microsoft Corporation. All rights reserved. |
| Microsoft.Extensions.DependencyInjection.Abstractions | 10.0.16 | MIT | © Microsoft Corporation. All rights reserved. |
| Microsoft.Extensions.Logging.Abstractions | 10.0.16 | MIT | © Microsoft Corporation. All rights reserved. |
| Microsoft.Extensions.Options | 10.0.16 | MIT | © Microsoft Corporation. All rights reserved. |
| Microsoft.Extensions.Primitives | 10.0.16 | MIT | © Microsoft Corporation. All rights reserved. |
| Microsoft.SqlServer.Server | 1.0.0 | MIT | © Microsoft Corporation. All rights reserved. |
| SSH.NET | 2026.0.1 | MIT | Copyright © Renci 2010–2026 |
| System.Threading.RateLimiting | 10.0.16 | MIT | © Microsoft Corporation. All rights reserved. |
| VirtualTerminal.WPF | 1.12.0 | Apache-2.0 (package `LICENSE.txt`) | Rikitav Tim4ik |
| VirtualTerminal | 1.12.0 | Apache-2.0 (package `LICENSE.txt`) | Rikitav Tim4ik |

The `Lemutec.RemoteViewing` core library is built from the modified source at revision `ba1c44e4eca1b2dfceb7792cc0668a34ee8ef468` in `third_party/RemoteViewing`; the app references that project directly. The lock graph therefore records the core as a project dependency, not as a distributed NuGet core binary. WayPoint adds handling for a stream-close race in `VncClient.ThreadMain`. The WPF control binary remains the 1.2.1 NuGet package. Its NuGet metadata declares MIT, while the corresponding upstream repository README and `LICENSE.txt` state BSD 2-Clause. Both facts are recorded here; the source notice and zlib notice are reproduced below.

The SSH terminal renderer uses `VirtualTerminal.WPF` and `VirtualTerminal` 1.12.0 from the repository and commit listed in the table. Both packages include Apache License 2.0 as `LICENSE.txt`; the exact package license is preserved in [`licenses/VirtualTerminal-Apache-2.0.txt`](licenses/VirtualTerminal-Apache-2.0.txt) and copied into the application output.

## MIT license text and attributions

The following resolved packages declare the MIT license in their NuGet metadata. Copyright information is taken from each package nuspec where it is present.

- `Velopack` 1.2.161 — Copyright © Velopack Ltd. All rights reserved.

- `BouncyCastle.Cryptography` 2.7.0 — Copyright (c) 2000–2026 The Legion of the Bouncy Castle Inc.
- `Lemutec.RemoteViewing.WPF` 1.2.1 — NuGet authors: James F. Bellinger and Lemutec. Its nuspec does not state a copyright notice; the upstream repository's copyright and BSD 2-Clause notice are reproduced below.
- `Microsoft.Bcl.Cryptography` 10.0.16; `Microsoft.Data.SqlClient` 8.0.0; `Microsoft.Data.SqlClient.Extensions.Abstractions` 8.0.0; `Microsoft.Data.SqlClient.Internal.Logging` 8.0.0; `Microsoft.Extensions.Caching.Abstractions` 10.0.16; `Microsoft.Extensions.Caching.Memory` 10.0.16; `Microsoft.Extensions.DependencyInjection.Abstractions` 10.0.16; `Microsoft.Extensions.Logging.Abstractions` 10.0.16; `Microsoft.Extensions.Options` 10.0.16; `Microsoft.Extensions.Primitives` 10.0.16; `Microsoft.SqlServer.Server` 1.0.0; `System.Threading.RateLimiting` 10.0.16 — © Microsoft Corporation. All rights reserved.
- `SSH.NET` 2026.0.1 — Copyright © Renci 2010–2026.

MIT license text:

> MIT License
>
> Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the “Software”), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:
>
> The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.
>
> THE SOFTWARE IS PROVIDED “AS IS”, WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

## Microsoft SNI distribution terms

The exact license file from the locked `Microsoft.Data.SqlClient.SNI.runtime` NuGet package is copied into every portable archive and checked against the restored package during verification. Its terms authorize object-code distribution as part of an application, and also require distributors and external end users to agree to terms protecting the component at least as much as Microsoft's terms and require the distributor to indemnify Microsoft for specified claims. Including the license text in the archive does not itself implement those separate distribution requirements. Commercial or external distribution needs a reviewed WayPoint end-user/distributor agreement and confirmation that its terms meet the package requirements.

WayPoint generates its build-time Remote Desktop COM interop metadata from the installed Windows `mstscax.dll` type library using the Windows SDK .NET Framework 4.8 `AxImp.exe` tool. `tools/Generate-RdpInterop.ps1` records and automates that step. The project embeds the COM interface metadata into WayPoint, so the generated interop DLL is not included in the portable package. The Remote Desktop ActiveX control is supplied by Windows and is not bundled. See Microsoft's [Aximp documentation](https://learn.microsoft.com/en-us/dotnet/framework/tools/aximp-exe-windows-forms-activex-control-importer), [COM type embedding guidance](https://learn.microsoft.com/en-us/dotnet/standard/native-interop/how-to-add-references-to-type-libraries), and [interop deployment guidance](https://learn.microsoft.com/en-us/dotnet/standard/native-interop/deploying-an-interop-application).

The self-contained Windows package includes .NET runtime components. Their license terms are available from Microsoft at [dotnet.microsoft.com](https://dotnet.microsoft.com/).

## RemoteViewing source notice

The core library is built from the modified source at revision ba1c44e4eca1b2dfceb7792cc0668a34ee8ef468. WayPoint adds handling for a stream-close race in VncClient.ThreadMain. The WPF package remains version 1.2.1. The upstream source includes the following license and zlib notice:

RemoteViewing VNC Client/Server Library for .NET
Copyright (c) 2013, 2016-2018, 2025 James F. Bellinger <http://software.seekye.com/remoteviewing>
Copyright (c) 2026 Lemutec <https://github.com/lemutec/RemoteViewing>
All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.
2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND
ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT OWNER OR CONTRIBUTORS BE LIABLE FOR
ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
(INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND
ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.


For its zlib compression support, RemoteViewing contains a C# port of zlib's deflate code.
zlib's license is as follows:

Copyright notice:

 (C) 1995-2022 Jean-loup Gailly and Mark Adler

  This software is provided 'as-is', without any express or implied
  warranty.  In no event will the authors be held liable for any damages
  arising from the use of this software.

  Permission is granted to anyone to use this software for any purpose,
  including commercial applications, and to alter it and redistribute it
  freely, subject to the following restrictions:

  1. The origin of this software must not be misrepresented; you must not
     claim that you wrote the original software. If you use this software
     in a product, an acknowledgment in the product documentation would be
     appreciated but is not required.
  2. Altered source versions must be plainly marked as such, and must not be
     misrepresented as being the original software.
  3. This notice may not be removed or altered from any source distribution.

  Jean-loup Gailly        Mark Adler
  jloup@gzip.org          madler@alumni.caltech.edu
