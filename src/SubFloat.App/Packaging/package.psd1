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

    # Local translator library (built by native/subfloat-ct2/build.sh), copied to runtimes/win-x64/native/.
    Ct2Native    = 'native/subfloat-ct2/out/win-x64/subfloat_ct2.dll'

    # Native libraries every package must carry (paths relative to the app folder).
    RequiredNatives = @(
        'runtimes/win-x64/native/subfloat_ct2.dll',
        'runtimes/win-x64/whisper.dll',
        'runtimes/win-x64/ggml-whisper.dll',
        'runtimes/win-x64/ggml-base-whisper.dll',
        'runtimes/win-x64/ggml-cpu-whisper.dll',
        'runtimes/vulkan/win-x64/whisper.dll',
        'runtimes/vulkan/win-x64/ggml-whisper.dll',
        'runtimes/vulkan/win-x64/ggml-base-whisper.dll',
        'runtimes/vulkan/win-x64/ggml-cpu-whisper.dll',
        'runtimes/vulkan/win-x64/ggml-vulkan-whisper.dll',
        # Streaming English recognizer (org.k2fsa.sherpa.onnx.runtime.win-x64; a RID publish puts them in the app folder).
        'sherpa-onnx-c-api.dll',
        'onnxruntime.dll'
    )

    # Native runtime folders kept under runtimes/ (everything else is another OS or CPU and is removed).
    KeepRuntimes = @('runtimes/win-x64', 'runtimes/vulkan/win-x64')

    # Entries allowed outside the app folder of each archive.
    PortableRootEntries  = @('.portable', 'SubFloat.exe', 'Update.exe', 'THIRD_PARTY_NOTICES.md')
    InstallerRootEntries = @('[Content_Types].xml', '_rels/.rels', 'SubFloat.App.nuspec', 'setup.ico')

    # Release file names; {0} is the version.
    SetupName    = 'SubFloat-{0}-win-x64-Setup.exe'
    PortableName = 'SubFloat-{0}-win-x64-Portable.zip'
    SumsName     = 'SHA256SUMS.txt'
}
