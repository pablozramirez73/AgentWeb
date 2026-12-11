---
name: ios-build
description: Compilare l'app MAUI AgentWeb per iOS (solo macOS con Xcode): comando, proprietà AgentWebServer, ApnsPush, CoreClr. Usala quando serve una build iOS o un'installazione su device.
---

# Build dell'app MAUI iOS (solo macOS con Xcode)

```bash
dotnet build AgentWeb/AgentWeb.csproj -f net11.0-ios -c Release \
  -p:RuntimeIdentifier=ios-arm64 -p:AgentWebServer=https://<server>/
```

- `AgentWebServer` (default `http://localhost:5294/`) è compilato nell'app come `AssemblyMetadata`.
- Opzionali: `-p:ApnsPush=true` (richiede account Apple a pagamento), `-p:CoreClr=true` (CoreCLR al posto di Mono, sperimentale).
- Simulatore e device si comportano diversamente (push, camera, permessi): verifica sul device quando conta.
- Nessuna identità di firma Apple (certificati, provisioning profile, team ID) nel repo né nel `.csproj`.
