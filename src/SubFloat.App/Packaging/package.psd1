@{
    # Release packaging metadata (SPEC 4.8). Read by build.ps1 (-Task Publish / Pack) and Test-SubFloatPackage.ps1.
    # Velopack installs into %LocalAppData%\<PackId>; it must differ from the app data folder
    # %LocalAppData%\SubFloat (models, history, logs), which uninstall would otherwise delete.
    PackId       = 'SubFloat.App'
    PackTitle    = 'SubFloat'
    PackAuthors  = 'SubFloat contributors'
    MainExe      = 'SubFloat.exe'
    Runtime      = 'win-x64'
    Project      = 'src/SubFloat.App/SubFloat.App.csproj'

    # Exe and installer icon, relative to the repository root (drawn in-house, see Assets/Icons).
    Icon         = 'src/SubFloat.App/Assets/Icons/subfloat-app.ico'

    # Shipped next to the exe and at the root of the portable zip.
    Notices      = 'THIRD_PARTY_NOTICES.md'

    # Only the portable zip carries this file; it moves all app data into .\data\ next to the exe.
    PortableFlag = 'portable.flag'

    # Satellite assemblies kept in the publish output (the app UI is Vietnamese and English).
    UiCultures   = @('en', 'vi')

    # Native runtime folders kept under runtimes/ (everything else is another OS or CPU and is removed).
    KeepRuntimes = @('runtimes/win-x64', 'runtimes/vulkan/win-x64')

    # Release file names; {0} is the version.
    SetupName    = 'SubFloat-{0}-win-x64-Setup.exe'
    PortableName = 'SubFloat-{0}-win-x64-Portable.zip'
    SumsName     = 'SHA256SUMS.txt'
}
