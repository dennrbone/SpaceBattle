# Space Battle

Учебный серверный проект по объектно-ориентированному анализу и проектированию на C#/.NET. Однопоточное ядро принимает в очередь приказы движения, перемещает корабль на двумерном поле и возвращает результат обработки. Сценарий вызывается напрямую из модульных тестов. [Задачи и критерии готовности](BACKLOG.md)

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

Coverlet сохраняет отчёт `coverage.cobertura.xml` в `tests/SpaceBattle.UnitTests/TestResults/`. Критерий проекта — 100% покрытия исполняемых строк и измеряемых веток. Тесты добавляются вместе с реализацией каждой задачи.

## Проверка в GitHub Actions

Проверка **Tests and coverage** запускается при push в `main`, а также при открытии, обновлении и переоткрытии PR в `main`. Откройте вкладку **Checks** в PR, выберите эту проверку и разверните шаг **Check application coverage**. В журнале появятся счётчики строк и веток приложения или сообщение, что покрытие пустого каркаса пока не измеряется.

Когда в `src/` появится код приложения, проверка потребует хотя бы один выполненный тест по TRX и отчёт Cobertura с измеряемыми строками приложения. Строки и ветки проверяются отдельно по абсолютным счётчикам. Допускается `0/0` веток, если отчёт содержит измеряемые строки. Покрытие тестового кода исключается.

После первого успешного запуска откройте **Settings → Branches** в репозитории и создайте или отредактируйте правило защиты для `main`. Включите **Require status checks to pass before merging**, найдите **Tests and coverage** и сохраните правило. [Инструкция GitHub по защите веток](https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/managing-protected-branches/managing-a-branch-protection-rule#creating-a-branch-protection-rule)

Контрольные сценарии проверки покрытия можно запустить из корня командой `python3 -B -m unittest discover -s .github/scripts`.
