@echo off
setlocal
set "ZCODE_RES=%LOCALAPPDATA%\Programs\ZCode\resources"
if not exist "%ZCODE_RES%\glm\provider\zcode-builtin.json" if exist "%ZCODE_RES%\config\provider\zcode-builtin.json" (
  if not exist "%ZCODE_RES%\glm\provider" mkdir "%ZCODE_RES%\glm\provider"
  copy /y "%ZCODE_RES%\config\provider\zcode-builtin.json" "%ZCODE_RES%\glm\provider\zcode-builtin.json" >nul
)
set "ELECTRON_RUN_AS_NODE=1"
"%LOCALAPPDATA%\Programs\ZCode\ZCode.exe" "%ZCODE_RES%\glm\zcode.cjs" %*
