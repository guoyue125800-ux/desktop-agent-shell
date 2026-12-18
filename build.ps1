# Desktop Agent Shell build script (Windows, .NET Framework csc)
# Prerequisite: place Microsoft.Web.WebView2.Core.dll and Microsoft.Web.WebView2.WinForms.dll
# (from the official Microsoft WebView2 SDK / NuGet package) into .\lib\ before building.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = Get-ChildItem 'C:\Windows\Microsoft.NET\Framework64\v4*\csc.exe' | Sort-Object FullName -Descending | Select-Object -First 1
& $csc.FullName /nologo /target:winexe "/out:$root\DesktopAgent.exe" /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Web.Extensions.dll /reference:System.Security.dll /reference:"C:\Windows\Microsoft.NET\assembly\GAC_MSIL\System.Speech\v4.0_4.0.0.0__31bf3856ad364e35\System.Speech.dll" /reference:"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF\WindowsBase.dll" /reference:"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF\UIAutomationClient.dll" /reference:"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF\UIAutomationTypes.dll" "/reference:$root\lib\Microsoft.Web.WebView2.Core.dll" "/reference:$root\lib\Microsoft.Web.WebView2.WinForms.dll" "$root\Host.cs" "$root\NativeGateway.cs" "$root\UserIsolation.cs" "$root\Host.Native.cs" "$root\NativeSelfTest.cs" "$root\P0Core.cs"
"exit=$LASTEXITCODE"
Get-Item "$root\DesktopAgent.exe" -ErrorAction SilentlyContinue | Select-Object Name,Length,LastWriteTime
