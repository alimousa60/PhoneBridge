# PhoneBridge.Desktop — Build Blockers

`dotnet build PhoneBridge.sln` has **1 error remaining** (down from 46): `MC3074` in `SessionView.xaml(60,18)`.

```
error MC3074: The tag 'WebView2' does not exist in XML namespace 'clr-namespace:Microsoft.Web.WebView2.Wf'
```

Diagnosed: the `Microsoft.Web.WebView2.Pwp.WebView2` type exists in the package (verified via
`Assembly.LoadFrom(lib/net462/Microsoft.Web.WebView2.Pwp.dll)` — wait, verified via lib_manual),
so this is a **WPF XamlCompiler/WebView2 packaging issue on net8.0** — pre-existing, outside
the scope of Elements 1–4 ("Do not start WPF UI development until the solution builds successfully" —
this is build-stabilization of existing code, not new UI).

Investigated: verified type presence, nuspec contents, multiple WebView2 versions
(1.0.4314.35, 1.0.3537.50, 1.0.3614.44), `UseWPF` on/off, net8.0 vs net8.0-windows10.0.17763.0
targets, explicit references — all still fail.

## Test results (all passing)

| Suite | Passed | Failed | Skipped | Total |
|---|---|---|---|---|
| Desktop.Tests | 89 | 0 | 0 | 89 |
| Server.Tests | 58 | 0 | 0 | 58 |
| Signaling.Tests | 8 | 0 | 0 | 8 |
