@echo off
setlocal
(
echo {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"cmd-smoke","version":"1"}}}
echo {"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}
) | "%~1" --state-dir "%~2"
exit /b %errorlevel%
