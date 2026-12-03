param(
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version = '1.5.17'
)

$ErrorActionPreference = 'Stop'
$repository = 'zetaits/KioskClinicaPC'
$ref = "release/equipment-$Version"
$workflowApi = "repos/$repository/actions/workflows/equipment-setup.yml"
$apiVersion = 'X-GitHub-Api-Version: 2026-03-10'

$head = & git -C $PSScriptRoot rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'No se pudo identificar la revisión local.' }
$changes = & git -C $PSScriptRoot status --porcelain
if ($LASTEXITCODE -ne 0 -or $changes) { throw 'Ejecuta el comando desde la copia de publicación sin cambios locales.' }
$publishedHead = & gh api -H $apiVersion "repos/$repository/git/ref/heads/$ref" --jq .object.sha
if ($LASTEXITCODE -ne 0 -or $publishedHead -ne $head) {
    throw "La revisión local debe coincidir con la rama $ref de GitHub."
}

& (Join-Path $PSScriptRoot 'deploy-server-vps.ps1')
$readiness = & curl.exe --fail --silent --show-error --retry 5 --retry-delay 2 --max-time 15 'https://panel.clinicapc.es/health/ready'
if ($LASTEXITCODE -ne 0 -or ($readiness | ConvertFrom-Json).status -ne 'ok') {
    throw 'La comprobación pública de la VPS no devolvió un estado correcto.'
}

$dispatch = @{ ref = $ref; inputs = @{ version = $Version; sync_manifests = $true } } | ConvertTo-Json -Compress
$response = $dispatch | & gh api -X POST -H $apiVersion "$workflowApi/dispatches" --input -
if ($LASTEXITCODE -ne 0 -or -not $response) {
    throw 'La VPS está desplegada, pero GitHub no devolvió una ejecución de publicación.'
}
$run = $response | ConvertFrom-Json
if (-not $run.workflow_run_id) { throw 'GitHub no devolvió el identificador de la ejecución.' }
Write-Host "Publicación privada de $Version en GitHub: $($run.html_url)"
& gh run watch $run.workflow_run_id --repo $repository --exit-status --interval 10
if ($LASTEXITCODE -ne 0) { throw "GitHub no confirmó la publicación. Revisa $($run.html_url)." }
Write-Host "Candidata privada $Version disponible en el panel para el piloto."
