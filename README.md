# Space Battle

Учебный серверный проект по объектно-ориентированному анализу и проектированию на C#/.NET (ТЗ №1). Включает однопоточное ядро боя с очередью приказов, кодогенерацию адаптеров и регистраций IoC, конфигурируемые правила движения и столкновений, регистрацию игроков, проверку и изолированный запуск C#/.NET-программ, рейтинговый подбор с правом отказа, пересчёт рейтинга Elo, историю встреч, наблюдение за боем и сквозной сценарный тест. В ТЗ №2 добавлен обмен с агентами по WebSocket. [Задачи и критерии готовности](BACKLOG.md)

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

Критерий проекта — 100% покрытия исполняемых строк и измеряемых веток для `src/` (ядро и WebSocket) и `tools/SpaceBattle.AdapterGenerator` в одном отчёте Cobertura.

## ТЗ №2. WebSocket для агентов

Подключите библиотеку `src/SpaceBattle.WebSockets` к хосту ASP.NET Core. Передайте экземпляр `SpaceBattleServer`, который выдал сессии через `Login`. Подготовленный бой и идентификаторы участников передайте планировщику. Один экземпляр `BattleAgentSnapshots` связывает планировщик с маршрутом.

```csharp
using SpaceBattle.Core;
using SpaceBattle.WebSockets;

var snapshots = new BattleAgentSnapshots();
using var scheduler = new BattleScheduler(workerCount: 4, snapshots);
app.UseWebSockets();
app.MapBattleAgents(server, scheduler, snapshots);
var game = scheduler.StartBattle(battleId, player1Id, player2Id, preparedBattle);
await app.RunAsync();
```

Каждый агент открывает `GET /ws/battles/{battleId}` с заголовком `Authorization: Bearer <AuthSession.Token>`. Для сетевого подключения используйте `wss://`. Сервер возвращает HTTP 401 при недействительном токене и 403, если маршрут боя недоступен этому игроку.

При открытии запроса планировщик отправляет обоим агентам текстовый JSON с полями `BattleId`, `Step` и `Snapshot`. `Step` совпадает с `Snapshot.Step`. Во время ожидания игра может обработать до десяти тиков. Ранний ответ исполняется на ближайшем кванте, а после двух ответов планировщик публикует следующий запрос. На десятом тике при отсутствии ответа игра освобождает рабочий поток до поступления недостающего пакета.

Пример ответа по снимку 100 в бою 1

```json
{
  "BattleId": 1,
  "ReplyToStep": 100,
  "MessageId": "8ae5b362-1b7c-4a14-8cd2-58f8efaba822",
  "Orders": [{ "ShipId": 10, "Kind": "Move" }]
}
```

Для пропуска хода отправьте `"Orders": []`. У каждого приказа обязательны `ShipId` и `Kind` (`Move`, `RotateClockwise`, `RotateCounterClockwise`, `Fire` или `Refuel`). Для `Refuel` передайте также `TankerShipId` и `TransferAmount`. Сервер берёт `PlayerId` из сессии и игнорирует это поле в JSON. Размер сообщения ограничен 64 КиБ, поддерживаются фрагменты.

`ReplyToStep` указывает номер снимка, на основании которого агент принял решение. Если к моменту отправки симуляция уже на тике 110, значение остаётся равным 100. Endpoint передаёт пакет в `SpaceBattle.Core.Receiver.Receive`.

После подтверждения постановки в очередь агент получает сообщение

```json
{
  "BattleId": 1,
  "ReplyToStep": 100,
  "MessageId": "8ae5b362-1b7c-4a14-8cd2-58f8efaba822",
  "Status": "Accepted"
}
```

`Accepted` подтверждает постановку пакета в очередь или буфер переноса. При временной недоступности очереди приходит `RetryLater`, и агент может повторить пакет с тем же `MessageId`. `Rejected` содержит `Reason` из `ReplyReceipt`. При ошибке номера снимка также передаётся `ExpectedReplyToStep`, если запрос открыт. Например, `ClosedGeneration` относится к закрытому запросу, `NotPublished` — к будущему шагу, а `UnknownGeneration` — к шагу, на котором запрос не открывался.

### Переподключение до подтверждения

1. Подключитесь к тому же бою с действующим токеном того же игрока. Допускается новая сессия этого игрока. Новое соединение заменяет предыдущее для этой пары игрока и боя.
2. Если запрос открыт, сервер повторяет сохранённый снимок этого запроса с прежним шагом. Повторите неподтверждённый пакет с теми же `MessageId`, `ReplyToStep` и списком приказов в исходном порядке.
3. `Receiver` вернёт сохранённое `Accepted` без повторной постановки приказов в очередь. Такой повтор доступен и после завершения боя. Изменение шага или приказов для принятого UUID возвращает `Rejected` с причиной `MessageIdConflict`. Для нового пакета используйте новый UUID.

Если исходящая очередь соединения переполнена, сервер закрывает его. При переподключении открытый запрос и принятые пакеты восстанавливаются из состояния планировщика. Состояние хранится в памяти процесса.

Проверка с локальным Kestrel

```sh
dotnet test --filter "FullyQualifiedName~BattleAgentEndpointTests"
```

[Методика и результаты нагрузочного теста с Kestrel и планировщиком](docs/WEBSOCKET_LOAD.md).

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

Проверка **Tests and coverage** запускается при push в `main`, а также при открытии, обновлении и переоткрытии PR в `main`. Откройте вкладку **Checks** в PR, выберите эту проверку и разверните шаг **Check application coverage**. В журнале появятся счётчики строк и веток для `src/` и `tools/SpaceBattle.AdapterGenerator/`.

Проверка требует хотя бы один выполненный тест по TRX и единый отчёт Cobertura с измеряемыми строками обоих проектов. Строки и ветки проверяются отдельно по абсолютным счётчикам (100% строк и 100% веток). Допускается `0/0` веток, если у проекта есть измеряемые строки. Покрытие тестового кода исключается.

После первого успешного запуска откройте **Settings → Branches** в репозитории и создайте или отредактируйте правило защиты для `main`. Включите **Require status checks to pass before merging**, найдите **Tests and coverage** и сохраните правило. [Инструкция GitHub по защите веток](https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/managing-protected-branches/managing-a-branch-protection-rule#creating-a-branch-protection-rule)

Контрольные сценарии проверки покрытия можно запустить из корня командой `python3 -B -m unittest discover -s .github/scripts`.
