# SystemReduct

**A native Windows resource monitor and optimizer for CPU, RAM, disk, GPU and network — built with C# and WPF.**

SystemReduct combines real-time system monitoring, per-process controls and one-click profiles in a lightweight Windows desktop application. It is also a practical study project for Win32 and Native NT APIs.

[![CI](https://github.com/raffaelpena/SystemReduct/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/raffaelpena/SystemReduct/actions/workflows/ci.yml)
[![Latest release](https://img.shields.io/github/v/release/raffaelpena/SystemReduct?display_name=tag)](https://github.com/raffaelpena/SystemReduct/releases)
[![License: not specified](https://img.shields.io/badge/license-not%20specified-lightgrey)](#license)

[Português (Brasil)](#português-br)

---

## What it does

- **System monitoring:** live CPU, RAM, disk, GPU and network information.
- **Memory tools:** selective working-set and Windows memory-list operations.
- **CPU controls:** EcoQoS / Efficiency Mode, per-process CPU limits, affinity and priority controls.
- **Profiles:** Default, Game Mode and Power Saving Mode.
- **Disk and network tools:** per-process I/O information, temporary-file cleanup and DNS cache flush.
- **Process rules:** save per-process rules and apply them when matching processes run.
- **Shortcuts and tray mode:** global hotkeys and background operation.
- **API study log:** inspect Win32/NT calls and returned status codes.

> SystemReduct does not guarantee higher FPS or faster performance on every PC. Resource-management actions have trade-offs and results depend on the workload and hardware. Review what each action does before applying it.

## Download

The currently published binary is **v1.0.0**:

**[Download SystemReduct.exe](https://github.com/raffaelpena/SystemReduct/releases/download/v1.0.0/SystemReduct.exe)** · [All releases](https://github.com/raffaelpena/SystemReduct/releases)

**Version note:** the v1.0.0 executable was published before the security-hardening changes now present on `main`. The source branch therefore contains newer changes than that downloadable binary. A refreshed release should be published after the updated build and validation are complete.

## Requirements

- Windows 10 or Windows 11, 64-bit.
- .NET Framework 4.8.
- Administrator permissions are needed for some system-level operations. The application can also run in standard-user mode, with reduced capabilities.

## Build from source

The project uses the Windows .NET Framework compiler and does not require third-party NuGet packages.

Open PowerShell in the repository directory:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Configuration Release
.\bin\SystemReduct.exe
```

For a Debug build:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Configuration Debug
```

Run the test suite:

```powershell
powershell -ExecutionPolicy Bypass -File .\tests\run-tests.ps1
```

The GitHub Actions workflow builds Debug and Release and runs the isolated test suite on Windows.

## Safety and permissions

Some features call Windows APIs that can change process scheduling, memory state, startup configuration or temporary files. Use administrator mode only when required, save your work before testing system-level operations, and report reproducible problems through [GitHub Issues](https://github.com/raffaelpena/SystemReduct/issues).

## Contributing

Contributions are welcome, especially reproducible bug reports, documentation improvements and carefully tested changes.

1. Read [CONTRIBUTING.md](CONTRIBUTING.md).
2. Check the existing [Issues](https://github.com/raffaelpena/SystemReduct/issues) before starting work.
3. For larger changes, open an issue first to discuss the approach.
4. Include tests for behavior and security-sensitive changes.

The project intentionally targets **C# 5 / .NET Framework 4.8** and avoids external dependencies. Please preserve that compatibility unless a change is discussed and approved first.

## Project roadmap

The roadmap is tracked publicly through [GitHub Issues](https://github.com/raffaelpena/SystemReduct/issues). Suggested areas include:

- More user-facing documentation and screenshots.
- A Windows 10 / Windows 11 validation matrix.
- Additional regression tests for system-level operations.
- Accessibility and usability improvements.

## License

No open-source license has been selected for this repository yet. Until a license is added, do not assume that the source code may be redistributed, modified or used commercially. Please open an issue if you would like to discuss licensing.

---

## Português (BR)

**Monitor e otimizador nativo de recursos do Windows para CPU, RAM, disco, GPU e rede — desenvolvido em C# e WPF.**

O SystemReduct reúne monitoramento em tempo real, controles por processo e perfis de um clique. Também é um projeto prático para estudar APIs Win32 e Native NT.

### Funcionalidades

- **Monitoramento:** informações de CPU, RAM, disco, GPU e rede em tempo real.
- **Memória:** operações seletivas de Working Sets e listas de memória do Windows.
- **CPU:** EcoQoS / Modo de Eficiência, limites de CPU por processo, afinidade e prioridade.
- **Perfis:** Padrão, Modo Jogo e Modo Economia.
- **Disco e rede:** I/O por processo, limpeza de temporários e limpeza do cache DNS.
- **Regras por processo:** salva regras e reaplica quando os processos correspondentes são iniciados.
- **Atalhos e bandeja:** atalhos globais e execução em segundo plano.
- **Log de APIs:** consulta chamadas Win32/NT e seus códigos de retorno.

> O SystemReduct não garante aumento de FPS ou melhora de desempenho em todos os computadores. Operações de gerenciamento de recursos têm vantagens e trade-offs que dependem do hardware e da carga de trabalho.

### Download

O executável atualmente publicado é o **v1.0.0**:

**[Baixar SystemReduct.exe](https://github.com/raffaelpena/SystemReduct/releases/download/v1.0.0/SystemReduct.exe)** · [Todas as versões](https://github.com/raffaelpena/SystemReduct/releases)

**Atenção à versão:** o executável v1.0.0 foi publicado antes das alterações de hardening de segurança que agora estão na branch `main`. Portanto, o código-fonte atual contém mudanças mais recentes que o binário disponível. Uma nova versão deve ser publicada depois da compilação e validação atualizadas.

### Requisitos

- Windows 10 ou Windows 11, 64 bits.
- .NET Framework 4.8.
- Algumas operações do sistema exigem permissões de administrador. O aplicativo também pode ser executado como usuário comum, com recursos limitados.

### Compilar

No PowerShell, dentro da pasta do repositório:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Configuration Release
.\bin\SystemReduct.exe
```

Para compilar em Debug, use `-Configuration Debug`. Para executar os testes:

```powershell
powershell -ExecutionPolicy Bypass -File .\tests\run-tests.ps1
```

### Contribuir

Leia o [guia de contribuição](CONTRIBUTING.md), procure tarefas abertas em [Issues](https://github.com/raffaelpena/SystemReduct/issues) e inclua testes em alterações de comportamento ou segurança.

O projeto mantém compatibilidade com **C# 5 / .NET Framework 4.8** e evita dependências externas. Não altere esses requisitos sem discutir a proposta primeiro.

### Licença

Ainda não foi definida uma licença open source para este repositório. Até que uma licença seja adicionada, não presuma que o código pode ser redistribuído, modificado ou usado comercialmente.
