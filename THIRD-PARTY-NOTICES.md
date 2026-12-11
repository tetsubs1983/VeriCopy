# 第三者ソフトウェア / Third-party notices

VeriCopy 自体のソースコードは MIT ライセンス (`LICENSE`) です。次のコンポーネントはそれぞれのライセンスに従います。

## .NET ランタイム / ライブラリ (System.IO.Hashing を含む)

- <https://github.com/dotnet/runtime>
- Copyright (c) .NET Foundation and Contributors
- ライセンス: **MIT**
- `VeriCopy.exe` / `vcopy.exe` (単体で動く版) には .NET ランタイムが同梱されています。
  ハッシュ計算 (xxHash128) には NuGet パッケージ [System.IO.Hashing](https://www.nuget.org/packages/System.IO.Hashing) を使用しています。

## WPF (Windows Presentation Foundation)

- <https://github.com/dotnet/wpf>
- Copyright (c) .NET Foundation and Contributors
- ライセンス: **MIT**

## Inno Setup (インストーラーの作成のみ)

- <https://jrsoftware.org/isinfo.php>
- Copyright (C) 1997-2026 Jordan Russell, Portions Copyright (C) 2000-2026 Martijn Laan
- インストーラー (`VeriCopy-<版>-Setup.exe`) は Inno Setup で作成しています。Inno Setup のライセンスにより、作成したインストーラーは自由に配布できます。
  VeriCopy の実行ファイル自体には Inno Setup のコードは含まれません。
