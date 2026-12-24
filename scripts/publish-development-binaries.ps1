param(
    [Parameter(Mandatory)][ValidateSet('linux-x64','win-x64')][string]$Target,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$Source,
    [Parameter(Mandatory)][string]$Output
)
$ErrorActionPreference = 'Stop'
if ($Version -cnotmatch '^0\.0\.0-dev\.[1-9][0-9]*\.[1-9][0-9]*$' -or
    $Source -cnotmatch '^[a-f0-9]{40}$' -or (git rev-parse HEAD) -cne $Source -or
    $IsWindows -ne ($Target -eq 'win-x64')) { throw 'Incorrect development target or identity.' }
$common = @('-c','Release','-r',$Target,'--self-contained','true',"-p:Version=$Version",
    "-p:InformationalVersion=$Version","-p:SourceRevisionId=$Source",
    '-p:IncludeSourceRevisionInInformationalVersion=false','-p:TreatWarningsAsErrors=true',
    '-p:NuGetLockFilePath=obj/dev456.lock.json')
$native = @('-p:PublishAot=true')
if ($IsLinux) {
    if (!$env:HABY_AOT_C_COMPILER) { throw 'Validated Native AOT compiler required.' }
    $native += @("-p:CppCompilerAndLinker=$env:HABY_AOT_C_COMPILER", '-p:LinkerFlavor=bfd')
}
$null = New-Item -ItemType Directory -Path $Output
foreach ($project in 'habyctl','Haby.Developer','Haby.Operator.Host') {
    $server = $project -eq 'Haby.Operator.Host'
    [string[]]$flags = if ($server) { @('-p:PublishSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true') } else { $native }
    dotnet publish "src/$project/$project.csproj" @common @flags -o "$Output/$project"
    if ($LASTEXITCODE) { throw "Publish failed for $project" }
    if (!$server) {
        $assets = Get-Content "src/$project/obj/project.assets.json" -Raw | ConvertFrom-Json
        $libraries = $assets.libraries.PSObject.Properties.Name
        $compiler = @($libraries | Where-Object { $_.StartsWith('Microsoft.DotNet.ILCompiler/') })
        if ($compiler.Count -ne 1 -or $libraries -cnotcontains "runtime.$Target.$($compiler[0])" -or
            [version]$compiler[0].Split('/')[1] -lt [version]'10.0.14') { throw 'Missing patched Native AOT toolchain.' }
    }
}
$null = New-Item -ItemType Directory -Path "$Output/archives"
node scripts/development-build.mjs pack "$Output/archives" $Target $Output
if ($LASTEXITCODE) { throw 'Archive creation failed.' }