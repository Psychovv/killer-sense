# killer-sense: guia para agentes

Visão geral do projeto no [README.md](README.md); decisões em [docs/arquitetura.md](docs/arquitetura.md); testes no notebook em [docs/testes-hardware.md](docs/testes-hardware.md).

## Build e testes

O Windows só tem o runtime do .NET 6. O SDK do .NET 10 (10.0.403, ver `global.json`) é um zip portátil em `tools\dotnet` (fora do git). Use sempre ele, pelo caminho:

```bash
./tools/dotnet/dotnet build KillerSense.slnx -nologo -v q
./tools/dotnet/dotnet test tests/KillerSense.Tests -nologo -v q
```

- `TreatWarningsAsErrors` está ligado: aviso quebra o build.
- O app tem trimming: use `LibraryImport` e JSON por source generator, nada de reflexão.
- Arquivos em LF; scripts `.ps1` em CRLF e **sem acentos** (o PowerShell 5.1 lê UTF-8 sem BOM como ANSI).
- O notebook tem 16 GB e costuma estar com 90%+ de RAM em uso: depois de compilar, rode `./tools/dotnet/dotnet build-server shutdown`.

## Testar sem hardware

```bash
./tools/dotnet/dotnet run --project src/KillerSense.Service -- --simulated --sim-gpu
./tools/dotnet/dotnet run --project src/KillerSense.App -- --simulated
```

Não precisa de administrador e não chama o firmware nem o driver da GPU. Usa outro pipe e outro log (`%ProgramData%\KillerSense\logs\simulated-service-*.log`), então roda ao lado da versão instalada. Ao terminar, pare só os processos cujo caminho está dentro do repositório (`src\...\bin\`).

## Instalar ou atualizar no notebook

1. **Publicar** (sem administrador): `.\scripts\install\publish.ps1` gera `publish\App` e `publish\Services`, autocontidos (o .NET 10 vai junto).
2. **Instalar** (precisa de administrador, ou seja, do UAC aprovado pelo usuário no notebook). Rode em segundo plano, porque `-Wait` segura até o usuário aprovar:

   ```powershell
   Start-Process powershell -Verb RunAs -Wait -ArgumentList '-NoProfile','-ExecutionPolicy','Bypass','-File','C:\Users\vinic\OneDrive\Documentos\projects\killer-sense\scripts\install\update-all.ps1'
   ```

   O `update-all.ps1` fecha o app, troca os serviços e o app e grava o log em `%TEMP%\killer-sense-install.log`.
3. **Conferir**:
   - o log termina com `RESULTADO: OK`;
   - `Get-Service KillerSense, KillerSenseWatchdog` mostra os dois `Running`;
   - o log do serviço (`%ProgramData%\KillerSense\logs\service-*.log`, o mais recente) mostra o início e depois `Estado "Curve"`.
4. **Reabrir o app** como usuário comum: `Start-Process 'C:\Program Files\KillerSense\App\KillerSense.exe'`. Aberto sem `--autostart`, ele manda `Enable` ao serviço.

Para só os serviços: `update-services.ps1 -PublishDir <repo>\publish`. Primeira instalação: `install-services.ps1` e `install-app.ps1`. Remover: `uninstall-services.ps1`.

## Regras

- **Peça ao usuário antes** de instalar, de gravar no firmware (fans, luz, modos, bateria, GPU) fora do modo simulado e de dar push.
- **Nunca mate os serviços instalados** (`KillerSense`, `KillerSenseWatchdog`). Para fechar o app, matar `KillerSense.exe` mantém a curva; o "Encerrar" da bandeja devolve as fans ao Auto.
- **Não traga janelas para a frente nem tire captura de tela** enquanto o usuário usa o notebook. Leia a interface por UI Automation (texto) ou pergunte.
- **Git**: commits pequenos, em inglês, **sem** a linha `Co-Authored-By`. Escreva a mensagem num arquivo UTF-8 sem BOM e use `git commit -F`. **Nunca** use force-push.
- Nada da Acer entra no repositório: dumps de firmware (`acpi-dump/`), engenharia reversa (`re/`) e saídas de teste (`recon-out/`) ficam fora do git.
