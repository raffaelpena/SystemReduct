# Contributing to SystemReduct

Thank you for considering a contribution.

## Before you start

- Search existing issues and pull requests to avoid duplicate work.
- For a substantial feature or behavior change, open an issue first and describe the use case.
- Do not start security-sensitive changes without discussing the threat model and test strategy.

## Development constraints

SystemReduct intentionally targets:

- C# 5
- .NET Framework 4.8
- Windows x64
- No third-party NuGet dependencies

Please preserve these constraints unless the maintainer explicitly approves a change.

## Build and test

Run the following from PowerShell at the repository root:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Configuration Debug
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Configuration Release
powershell -ExecutionPolicy Bypass -File .\tests\run-tests.ps1
```

Use a Windows environment. Some integration checks may require privileges or capabilities that are not available on every machine; document any skipped checks and the reason.

## Pull request checklist

- [ ] The change solves a clearly described problem.
- [ ] C# 5 / .NET Framework 4.8 compatibility is preserved.
- [ ] Debug and Release builds pass.
- [ ] Relevant tests were added or updated.
- [ ] Security-sensitive paths include regression tests.
- [ ] No unrelated files or generated binaries were included.
- [ ] The pull request explains risks, limitations and manual validation.

## Reporting bugs

Use the Bug Report issue template. Include the Windows version, steps to reproduce, expected behavior, actual behavior and relevant logs. Remove personal information from logs before posting.

## Proposing features

Use the Feature Request template. Explain the problem first, then the proposed behavior and any alternatives considered.

## Security issues

Do not publish exploit details for a suspected vulnerability in a public issue. Contact the maintainer privately through the contact method listed on the GitHub profile.
