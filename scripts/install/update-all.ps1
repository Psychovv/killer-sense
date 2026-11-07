<#
  killer-sense - atualiza servicos e app de uma vez (rodar como ADMINISTRADOR).
  (Sem acentos de proposito: o PowerShell 5.1 le UTF-8 sem BOM como ANSI.)
  Fecha o app se estiver aberto (matar o processo mantem a curva das fans; o "Encerrar" da bandeja
  devolveria o Auto), roda update-services.ps1 e install-app.ps1 e grava tudo em -Log.
  O log termina com "RESULTADO: OK" ou "RESULTADO: ERRO: <mensagem>": quem chamou sem ver a janela
  (Start-Process -Verb RunAs) le o log para saber como foi.
  Nao reabre o app: aberto daqui, ele rodaria como administrador.
  Uso: update-all.ps1 [-PublishDir <pasta>] [-Log <arquivo>]
       (padrao: publish\ na raiz do repositorio e %TEMP%\killer-sense-install.log)
#>
param([string]$PublishDir, [string]$Log)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not $PublishDir) { $PublishDir = Join-Path $root 'publish' }
if (-not $Log) { $Log = Join-Path $env:TEMP 'killer-sense-install.log' }
Start-Transcript -Path $Log -Force | Out-Null
try {
  $app = Get-Process -Name 'KillerSense' -ErrorAction SilentlyContinue
  if ($app) {
    $app | Stop-Process -Force
    $app | Wait-Process -Timeout 10 -ErrorAction SilentlyContinue
    'app fechado'
  }
  & (Join-Path $PSScriptRoot 'update-services.ps1') -PublishDir $PublishDir
  & (Join-Path $PSScriptRoot 'install-app.ps1') -PublishDir $PublishDir
  'RESULTADO: OK'
} catch {
  "RESULTADO: ERRO: $_"
} finally {
  Stop-Transcript | Out-Null
}
