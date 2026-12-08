@echo off
rem Builds the camera bridge with the C# compiler included in Windows (no SDK needed).
if not exist "%~dp0..\..\StreamingAssets\OdysseyPassthrough" mkdir "%~dp0..\..\StreamingAssets\OdysseyPassthrough"
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /platform:x64 /optimize+ /target:exe /out:"%~dp0..\..\StreamingAssets\OdysseyPassthrough\PassthroughBridge.exe" "%~dp0PassthroughBridge.cs"
