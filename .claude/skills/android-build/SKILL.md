---
name: android-build
description: Compilare l'app MAUI AgentWeb per Android (APK o AAB): script android_build.sh, proprietà AgentWebServer, firma debug/release, installazione con adb. Usala quando serve una build Android o un'installazione su telefono/emulatore.
---

# Build dell'app MAUI Android

Usa lo script, che compila, verifica e installa (log in `.logs/android-*.log`):

```bash
./android_build.sh                     # APK per produzione, installa e avvia sul primo dispositivo adb
./android_build.sh --no-install        # solo APK
./android_build.sh -s http://macbook.local:5294/   # server di sviluppo
./android_build.sh --help
```

Comando diretto equivalente:

```bash
dotnet build AgentWeb/AgentWeb.csproj -f net11.0-android -c Release \
  -p:AgentWebServer=https://agent.syntaxnode.work/ -p:AndroidPackageFormats=apk
```

- Output: `AgentWeb/bin/Release/net11.0-android/com.companyname.agentweb-Signed.apk`.
- `AgentWebServer` (default `http://localhost:5294/`) è compilato nell'app come `AssemblyMetadata`: senza, sul telefono l'app non mostra nulla.
- L'URL non si trova con grep nell'APK (assembly compressi in `libassembly-store.so`): verificalo in `AgentWeb/obj/Release/net11.0-android/android-arm64/linked/AgentWeb.dll`.
- Senza keystore la firma è quella di debug: installabile a mano, non pubblicabile. Per il Play Store: `--format aab --keystore <file> --alias <alias>` con la password in `AGENTWEB_ANDROID_KEYSTORE_PASS`.
- Mai keystore, password o alias nel repo né nel `.csproj`.
- adb non è nel PATH: usa `$ANDROID_HOME/platform-tools/adb`.
- Push Android via Pushy (`Pushy.SDK.MAUI.Android`, solo per `net11.0-android`).
