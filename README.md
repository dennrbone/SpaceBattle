# Space Battle

Учебный проект по объектно-ориентированному анализу и проектированию на C#/.NET (ТЗ №1). Включает однопоточное ядро боя с очередью приказов, кодогенерацию адаптеров и регистраций IoC, настраиваемые правила, запуск C#/.NET-агентов, рейтинговый подбор с правом отказа, рейтинг Elo, историю встреч и браузерное наблюдение за боями. [Задачи и критерии готовности](BACKLOG.md)

## Требования

Для текущего этапа нужен .NET 10 SDK (LTS) на Windows, Linux или macOS. Для Mac с Apple Silicon выберите SDK для Arm64. Для первичного восстановления пакетов нужен доступ к NuGet. [Загрузки .NET 10](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)

Официальные инструкции Microsoft по установке SDK

- [Windows](https://learn.microsoft.com/en-us/dotnet/core/install/windows)
- [Linux](https://learn.microsoft.com/en-us/dotnet/core/install/linux)
- [macOS](https://learn.microsoft.com/en-us/dotnet/core/install/macos)

## Браузерный интерфейс

Для клиента нужен Node.js 22.12+ из ветки 22 либо Node.js 24+. Из корня репозитория запустите сервер в первом терминале.

```sh
dotnet run --project src/SpaceBattle.Server
```

Во втором терминале установите зависимости и запустите Vite.

```sh
npm --prefix web ci
npm --prefix web run dev
```

Откройте [http://127.0.0.1:5173](http://127.0.0.1:5173). Клиент проксирует `/api` в ASP.NET Core на `http://127.0.0.1:8080`. Для другого адреса сервера задайте `SPACEBATTLE_API_URL` при запуске Vite.

Для двух игроков используйте два браузерных профиля или обычное и приватное окно. В каждом окне выберите готового агента. После допуска введите текст в поле «Правила матча» и подайте заявку. У обоих игроков должен быть одинаковый набор правил. Порядок строк и пробелы не влияют на подбор. [Штурмовик](web/src/agents/AssaultAgent.cs) · [Патрульный](web/src/agents/PatrolAgent.cs)

Для матча на 40 ходов выберите «Дальний рейд» в одном окне и «Перехватчик» в другом. Шаблоны заполняют правила топливного боя. После допуска агентов подайте заявки и следите за журналом событий. На 34-м шаге у истребителя «Дальнего рейда» остаётся 0 топлива, на 35-м сервер отклоняет движение, а на 36-м заправщик передаёт 3 единицы. [Дальний рейд](web/src/agents/EnduranceAgent.cs) · [Перехватчик](web/src/agents/InterceptorAgent.cs)

Пример текстовых правил с расходом двух единиц за перемещение.

```text
movement = Commands.CheckFuel, Commands.BurnFuel, Commands.Move
movementFuelCost = 2
shipCollision = Bounce
refuelEnabled = true
maxFuelTransfer = 3
allowDeclineOnRatingGap = false
```

`movement` содержит ровно один `Commands.Move`. Если добавить команды проверки и списания топлива, нужно указать `movementFuelCost`. Порядок команд в строке `movement` задаёт порядок исполнения сгенерированных команд. `shipCollision` принимает `Destroy` или `Bounce`. Остальные параметры по умолчанию отключают дозаправку и подтверждение при разрыве Elo, с лимитом 3 единицы для включённой дозаправки.

Каждому матчу соответствует адрес `/battles/:battleId`. Участники могут повторно открыть его из списка «Мои матчи» или обновить вкладку. Результаты и рейтинг браузерных матчей доступны, пока работает процесс сервера. По умолчанию между шагами 250 мс, настройка `SpaceBattle__WebTurnMilliseconds` задаёт интервал. При достижении 100 шагов с обеими уцелевшими командами ядро фиксирует ничью.

ASP.NET Core принимает идентификатор встроенного агента. Сервер компилирует его C#-исходник из ресурсов приложения.

Команды сборки клиента и автоматической проверки в браузере из корня репозитория.

```sh
npm --prefix web run build
npm --prefix web test
cd web
npx playwright install chromium
npm run test:e2e
```

Playwright сам запускает сервер и Vite на портах 18080 и 15173. Проверки проходят через настоящий ASP.NET Core и C#-агентов, включая два одновременно выполняющихся боя. Если в окружении задан HTTP-прокси, добавьте `127.0.0.1,localhost` в `NO_PROXY`.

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

Критерий проекта — 100% покрытия исполняемых строк и измеряемых веток в `src/` и `tools/SpaceBattle.AdapterGenerator/` в одном отчёте Cobertura.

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

Проверка **Tests and coverage** запускается при push в `main` и `develop`, а также при открытии, обновлении и переоткрытии PR в эти ветки. Откройте вкладку **Checks** в PR, выберите эту проверку и разверните шаг **Check application coverage**. В журнале появятся счётчики строк и веток для `src/` и `tools/SpaceBattle.AdapterGenerator/`.

Проверка требует хотя бы один выполненный тест по TRX и единый отчёт Cobertura с измеряемыми строками обоих проектов. Строки и ветки проверяются отдельно по абсолютным счётчикам (100% строк и 100% веток). Допускается `0/0` веток, если у проекта есть измеряемые строки. Покрытие тестового кода исключается.

После первого успешного запуска откройте **Settings → Branches** в репозитории и создайте или отредактируйте правило защиты для `main`. Включите **Require status checks to pass before merging**, найдите **Tests and coverage** и сохраните правило. [Инструкция GitHub по защите веток](https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/managing-protected-branches/managing-a-branch-protection-rule#creating-a-branch-protection-rule)

Контрольные сценарии проверки покрытия можно запустить из корня командой `python3 -B -m unittest discover -s .github/scripts`.
