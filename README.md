# Space Battle

Учебный серверный проект по объектно-ориентированному анализу и проектированию на C#/.NET (ТЗ №1). Включает однопоточное ядро боя с очередью приказов, кодогенерацию адаптеров и регистраций IoC, конфигурируемые правила движения и столкновений, регистрацию игроков, проверку и изолированный запуск C#/.NET-программ, рейтинговый подбор с правом отказа, пересчёт рейтинга Elo, историю встреч, наблюдение за боем и сквозной сценарный тест. [Задачи и критерии готовности](BACKLOG.md)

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
dotnet test --no-build --logger trx --results-directory TestResults \
  --collect "XPlat Code Coverage;Format=cobertura;IncludeTestAssembly=false;ExcludeByFile=**/tests/**"
python3 .github/scripts/check_coverage.py TestResults
```

Критерий проекта — 100% покрытия исполняемых строк и измеряемых веток по проектам `src/SpaceBattle.Core` и `tools/SpaceBattle.AdapterGenerator` в одном отчёте Cobertura.

## Сквозной сценарий и демонстрация на защите

Точная команда запуска сквозного сценария полного боя (регистрация и вход двух игроков, загрузка и допуск C#/.NET-программ, выбор правил, подбор, запуск закреплённых версий, бой через очередь приказов до заранее известного результата, статистика, история, пересчёт Elo и наблюдение):

```sh
dotnet test --filter "FullyQualifiedName~EndToEndBattleTests.FullLifecycleScriptedBattleReachesPredeterminedOutcome"
```

Отдельные тесты для демонстрации изменяемых требований ТЗ №1 и ключевых сценариев на защите:

- **Изменение правил движения через JSON и топливные настройки без пересборки**:
  ```sh
  dotnet test --filter "FullyQualifiedName~MovementRulesTests.BattlesInTheSameProcessExecuteTheirJsonOrder|FullyQualifiedName~BattleTests.BattlesResolveTheSameMovementKeyWithSeparateFuelRules"
  ```
- **Переключение столкновения кораблей с уничтожения на отскок через конфигурацию**:
  ```sh
  dotnet test --filter "FullyQualifiedName~BattleMechanicsTests.SwitchesShipCollisionBetweenDestroyAndBounceUsingOnlyConfiguration"
  ```
- **Объект со скоростью ниже скорости корабля через конфигурацию (метеорит)**:
  ```sh
  dotnet test --filter "FullyQualifiedName~BattleMechanicsTests.SpawnsMeteoritesPeriodicallyMovesThemSlowerThanShipsAndDeterminesWinner"
  ```
- **Предложение и отказ при разрыве рейтингов 50% с возвратом в подбор**:
  ```sh
  dotnet test --filter "FullyQualifiedName~MatchmakingAndServerTests.OffersProposalOnFiftyPercentRatingGapAndReturnsActivePlayersAfterDecline"
  ```
- **Наблюдение за боем (начальный снимок, обновления, отписка и изоляция боёв)**:
  ```sh
  dotnet test --filter "FullyQualifiedName~ObservationAndRatingTests.ObserverReceivesSnapshotAndIsolatedUpdatesUntilUnsubscribe"
  ```
- **Расширяемость без пересборки ядра и сервера (расход топлива на поворот через JSON, своя стратегия столкновений, подмена границ поля и калькулятора рейтинга)**:
  ```sh
  dotnet test --filter "FullyQualifiedName~MovementRulesTests.SupportsJsonFuelRulesForRotationAtomicReverseFireAndCustomCollisionStrategy|FullyQualifiedName~MovementRulesTests.ReplacesBoundaryStrategyInScopeWithoutModifyingMove|FullyQualifiedName~ObservationAndRatingTests.SupportsReplacingRatingCalculatorAndGapPolicyWithoutModifyingServer"
  ```

## Проверка в GitHub Actions

Проверка **Tests and coverage** запускается при push в `main`, а также при открытии, обновлении и переоткрытии PR в `main`. Откройте вкладку **Checks** в PR, выберите эту проверку и разверните шаг **Check application coverage**. В журнале появятся счётчики строк и веток для `src/` и `tools/SpaceBattle.AdapterGenerator/`. Последние запуски доступны на странице [Actions → CI](https://github.com/dennrbone/SpaceBattle/actions/workflows/ci.yml).

Проверка требует хотя бы один выполненный тест по TRX и единый отчёт Cobertura с измеряемыми строками обоих проектов. Строки и ветки проверяются отдельно по абсолютным счётчикам (100% строк и 100% веток). Допускается `0/0` веток, если у проекта есть измеряемые строки. Покрытие тестового кода исключается.

После первого успешного запуска откройте **Settings → Branches** в репозитории и создайте или отредактируйте правило защиты для `main`. Включите **Require status checks to pass before merging**, найдите **Tests and coverage** и сохраните правило. [Инструкция GitHub по защите веток](https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/managing-protected-branches/managing-a-branch-protection-rule#creating-a-branch-protection-rule)

Контрольные сценарии проверки покрытия можно запустить из корня командой `python3 -B -m unittest discover -s .github/scripts`.
