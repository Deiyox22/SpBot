@echo off
chcp 65001 >nul
rem Les jeux se connectent directement a leurs serveurs (sans SpBot) : les lignes du fichier hosts sont mises en commentaire.
net session >nul 2>&1 || (powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs" & exit /b)
powershell -NoProfile -Command "$p=\"$env:SystemRoot\System32\drivers\etc\hosts\"; (Get-Content $p) -replace '^\s*127\.0\.0\.1\s+(game\.aleaonline\.com|auth\.ziagames\.net)','# 127.0.0.1 $1' | Set-Content $p -Encoding ASCII; ipconfig /flushdns | Out-Null"
echo Les jeux se connectent maintenant SANS le bot. Relance ton jeu.
pause
