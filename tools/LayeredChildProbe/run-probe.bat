@echo off
rem 桌面子窗分层玻璃原型：主屏中央出现圆角半透明窗，停留 20 秒后自动退出，Esc 可提前退出。
rem 验证两件事：(1) 圆角玻璃是否真显示、不被黑底吞；(2) 按 Win+D 后是否还在。
cd /d "%~dp0bin\Release\net10.0-windows"
echo ============================================
echo  Layered glass child-window probe
echo  Look at CENTER of PRIMARY monitor.
echo  Press Win+D  -^> window should STAY.
echo  Press Esc    -^> quit early.
echo ============================================
echo  NOTE: cmd window covers the glass (child window stays at desktop layer).
echo  Use run-probe.vbs instead to hide this console.
dotnet LayeredChildProbe.dll 20
echo.
echo Probe exited. See probe.log in this folder.
pause
