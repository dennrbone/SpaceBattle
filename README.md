# Space Battle

Учебный серверный проект по объектно-ориентированному анализу и проектированию на C#/.NET. На первом этапе репозиторий содержит каркас для реализации ТЗ №1. [Задачи и критерии готовности](BACKLOG.md)

## Требования

Для текущего этапа нужен .NET 10 SDK (LTS) на Windows, Linux или macOS. Для Mac с Apple Silicon выберите SDK для Arm64. Для первичного восстановления пакетов нужен доступ к NuGet. [Загрузки .NET 10](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)

Официальные инструкции Microsoft по установке SDK

- [Windows](https://learn.microsoft.com/en-us/dotnet/core/install/windows)
- [Linux](https://learn.microsoft.com/en-us/dotnet/core/install/linux)
- [macOS](https://learn.microsoft.com/en-us/dotnet/core/install/macos)

## Сборка, тесты и покрытие

Команды одинаковы для всех трёх систем. Выполните их из корня репозитория.

```sh
dotnet restore
dotnet build
dotnet test
dotnet test --collect "XPlat Code Coverage"
```

Coverlet сохраняет отчёт `coverage.cobertura.xml` в `tests/SpaceBattle.UnitTests/TestResults/`. Цель проекта — 100% покрытия исполняемых строк и измеряемых веток. Тесты добавляются вместе с реализацией каждой задачи. На этапе пустого каркаса измерять покрытие ещё нечего.
