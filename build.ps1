$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
if (Get-Process cua-preview -ErrorAction SilentlyContinue) {
    Write-Host 'Stopping running cua-preview.exe ...'
    Get-Process cua-preview -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 300
}
Add-Type -Path 'cua-preview.cs' -ReferencedAssemblies System.Windows.Forms,System.Drawing -OutputAssembly 'cua-preview.exe' -OutputType WindowsApplication
Write-Host ('Built ' + (Join-Path $PSScriptRoot 'cua-preview.exe'))
