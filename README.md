# SystemReduct (C# / WPF Nativo — Estudo de APIs do Windows)

Aplicativo desktop em **C# + WPF** compilado diretamente com o compilador nativo do Windows (`.NET Framework 4.8` / `csc.exe`), **sem precisar instalar SDKs ou pacotes externos**.

Foi projetado com foco **prático e didático**, estendendo a arquitetura do **Mem Reduct** (RAM) para **CPU, Disco, GPU e Rede**.

---

## Como compilar e executar

No PowerShell, dentro da pasta `SystemReduct`:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
.\bin\SystemReduct.exe
```

> **Dica**: o app abre normalmente em modo usuário e possui um botão **"Reiniciar como Admin"** na barra lateral para liberar as APIs de kernel (Standby List, System File Cache, Modified Page List e processos elevados).

---

## Mapa de Estudo do Código-Fonte

| Arquivo | O que estudar nele |
| :--- | :--- |
| `src/Native/NtApi.cs` | Chamadas nativas não documentadas em `ntdll.dll`: `NtSetSystemInformation`, `NtQuerySystemInformation` (`SystemProcessorPerformanceInformation` por núcleo + `SystemMemoryListInformation` Standby/Modificada/Livre) e `NtSetInformationProcess` (`ProcessIoPriority`). |
| `src/Native/Kernel32Api.cs` | Elevação de privilégios (`AdjustTokenPrivileges`), **EcoQoS** (`ProcessPowerThrottling`), **Job Objects** (`JobObjectCpuRateControlInformation`), `EmptyWorkingSet`, `GetPerformanceInfo`, `GetProcessIoCounters` (Disco I/O por processo) e `GlobalMemoryStatusEx`. |
| `src/Native/PowerApi.cs` | Planos de Energia (`PowerGetActiveScheme` / `PowerSetActiveScheme`) e leitura de frequência/clock real da CPU (`CallNtPowerInformation` -> `ProcessorInformation`). |
| `src/Native/NetworkApi.cs` | Limpeza do cache DNS via `dnsapi.dll` (`DnsFlushResolverCache`). |
| `src/Native/HotkeyApi.cs` | Atalhos globais de teclado via `user32.dll` (`RegisterHotKey` / `WM_HOTKEY`: `Ctrl+Alt+M`, `Ctrl+Alt+G`, `Ctrl+Alt+E`). |
| `src/Services/MemoryReducer.cs` | Motor de limpeza de RAM (Working Sets, System File Cache, Standby List, Low-Priority Standby, Modified Page List, Combine Memory, Registry Cache). |
| `src/Services/ProfileManager.cs` | Perfis de 1 clique (**Padrão**, **Modo Jogo**, **Modo Economia**) que coordenam Plano de Energia, ProBalance, limpeza de RAM e contenção de apps em segundo plano com restauração limpa. |
| `src/Services/CpuReducer.cs` | Motor de "CPU Reduct": **ProBalance** automático, **EcoQoS** (Modo Eficiência), teto rígido de % de CPU via **Job Objects**, afinidade de núcleos e planos de energia. |
| `src/Services/DiskNetworkReducer.cs` | Prioridade de I/O de disco (`VeryLow`/`Normal`), limpeza segura de `%TEMP%` e Flush DNS. |
| `src/Services/SystemMonitor.cs` | Monitoramento em segundo plano de CPU, RAM, Disco (PDH), GPU (PDH `GPU Engine` + WMI) e Rede (`NetworkInterface`). |
| `src/Services/ProcessCatalog.cs` | Cálculo de CPU % por processo via delta de `TotalProcessorTime` e lista de proteção de processos críticos do Windows. |
| `src/Services/ConfigService.cs` | Persistência atômica em JSON formatado (`%AppData%\SystemReduct\config.json`) de todas as opções e regras por processo via `DataContractJsonSerializer`. |
| `src/Services/RuleEngine.cs` | Motor automático de regras permanentes por processo (aplica EcoQoS, CPU Cap, I/O Baixo, Afinidade e Trim RAM em processos novos/ativos e reverte ao pausar/excluir). |
| `src/Services/StartupService.cs` | Inicialização automática com o Windows via **Agendador de Tarefas (`schtasks /RL HIGHEST` — Admin sem UAC)** ou `HKCU\...\Run` com argumento `--minimized`. |
| `src/Services/ApiLogger.cs` | Registro ao vivo de todas as chamadas Win32/NT e seus retornos (`NTSTATUS` / Win32) exibido na aba **Log de APIs (Estudo)**. |
| `scripts/generate-icon.ps1` | Gerador vetorial do ícone multi-resolução `assets/SystemReduct.ico` (16/32/48/256px) embutido no `.exe`. |
| `src/UI/` | Interface Dark Fluent em WPF puro (`MainWindow.cs`, `GaugeControl.cs`, `SparklineCanvas.cs`, `Theme.cs`) + ícone dinâmico na bandeja do sistema. |
