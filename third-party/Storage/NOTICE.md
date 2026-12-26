# 本地存储依赖

直接采用已签名的 NuGet 包，版本和源文件摘要见 `scripts/windows-packages.json`。未修改程序集。使用系统提供的 winsqlite3.dll。

| 包 | 版本 | 许可与来源 |
|---|---|---|
| Microsoft.Data.Sqlite.Core | 10.0.12 | [NuGet](https://www.nuget.org/packages/Microsoft.Data.Sqlite.Core/10.0.12) · [MIT](MIT.LICENSE) · © Microsoft Corporation，.NET Foundation and Contributors |
| SQLitePCLRaw.core | 2.1.12 | [NuGet](https://www.nuget.org/packages/SQLitePCLRaw.core/2.1.12) · [Apache-2.0](SQLitePCLRaw.LICENSE) · Copyright 2014–2024 SourceGear, LLC |
| SQLitePCLRaw.provider.winsqlite3 | 2.1.11 | [NuGet](https://www.nuget.org/packages/SQLitePCLRaw.provider.winsqlite3/2.1.11) · [Apache-2.0](SQLitePCLRaw.LICENSE) · Copyright 2014–2024 SourceGear, LLC |

许可原文来自 [EF Core v10.0.12](https://github.com/dotnet/efcore/blob/v10.0.12/LICENSE.txt) 与 [SQLitePCL.raw v2.1.11](https://github.com/ericsink/SQLitePCL.raw/blob/v2.1.11/LICENSE.TXT)。
