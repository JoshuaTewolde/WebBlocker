# Publishes a new version of the Android app as a GitHub release. Obtainium on the phone
# picks it up and installs it.
#
#   .\release.ps1 "What changed"
#
# Needs: everything committed, the GitHub CLI signed in (gh auth login), and the signing
# key in %USERPROFILE%\.webblocker (signing.properties + webblocker-release.jks).
param([string]$Notes = "")
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$android = Join-Path $root 'android'

if (-not (Test-Path "$env:USERPROFILE\.webblocker\signing.properties")) {
    throw "The signing key isn't in $env:USERPROFILE\.webblocker. Restore it from your backup first: a different key can't update the installed app."
}
if (git -C $root status --porcelain) { throw 'Commit your changes first, so the release matches the code on GitHub.' }

# Raise the version.
$versionFile = Join-Path $android 'version.properties'
$code = [int]((Select-String -Path $versionFile -Pattern '^versionCode=(\d+)').Matches[0].Groups[1].Value) + 1
$name = "0.$code"
(Get-Content $versionFile) -replace '^versionCode=.*', "versionCode=$code" -replace '^versionName=.*', "versionName=$name" |
    Set-Content $versionFile

# Test and build the signed app.
if (-not $env:JAVA_HOME) {
    $env:JAVA_HOME = (Get-ChildItem 'C:\Program Files\Eclipse Adoptium' -Directory | Where-Object Name -like 'jdk-17*' | Select-Object -First 1).FullName
}
Push-Location $android
try {
    & .\gradlew.bat testDebugUnitTest assembleRelease --console=plain -q
    if ($LASTEXITCODE -ne 0) { git -C $root checkout -- $versionFile; throw 'Tests or build failed; nothing was released.' }
} finally { Pop-Location }

$apk = Join-Path $root "artifacts\WebBlocker-$name.apk"
New-Item -ItemType Directory -Force (Split-Path $apk) | Out-Null
Copy-Item (Join-Path $android 'app\build\outputs\apk\release\app-release.apk') $apk -Force

# Commit the version, tag it, and publish.
git -C $root commit -q -m "Android release $name" -- $versionFile
git -C $root tag "v$name"
git -C $root push -q origin HEAD "v$name"
if (-not $Notes) { $Notes = "WebBlocker for Android $name" }
gh release create "v$name" $apk --repo (git -C $root remote get-url origin) --title "WebBlocker $name" --notes $Notes
Write-Host "Released $name. Obtainium on the phone will offer it on its next check."
