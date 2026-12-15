@echo off
setlocal
set "DOTNET_BUNDLE_EXTRACT_BASE_DIR=%~dp0.extract"
"%~dp0ImageDelivery.exe" %*
exit /b %errorlevel%
