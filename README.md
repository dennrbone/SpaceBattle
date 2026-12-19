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

## ТЗ №2. Запуск сервера и подключение агентов

Проект `SpaceBattle.Server` запускает Kestrel с подготовленным боем №1 для игроков `alice` и `bob`. Пароли задаются перед запуском. Пример для Bash и Zsh из корня репозитория

```sh
read -rs BattleServer__AlicePassword
read -rs BattleServer__BobPassword
export BattleServer__AlicePassword BattleServer__BobPassword
dotnet run --project src/SpaceBattle.Server -- \
  --BattleServer:Address=127.0.0.1 --BattleServer:Port=5080 \
  --BattleServer:Workers=4 --BattleServer:IncomingCapacity=2 --BattleServer:OutgoingCapacity=8
```

Эти параметры адреса, порта, числа рабочих потоков и ёмкостей очередей действуют по умолчанию. Входящая ёмкость задаётся на бой, исходящая на соединение. Остановить процесс можно через Ctrl+C.

Для входа отправьте `POST http://127.0.0.1:5080/sessions` с JSON-полями `login` и `password`. Сервер выдаст сессию через `SpaceBattleServer.Login`. В отдельном терминале можно получить токен и открыть сокет через `wscat` следующим образом

```sh
AGENT_LOGIN=alice
read -rs AGENT_PASSWORD
export AGENT_LOGIN AGENT_PASSWORD
TOKEN=$(python3 -c 'import json, os; print(json.dumps({"login": os.environ["AGENT_LOGIN"], "password": os.environ["AGENT_PASSWORD"]}))' \
  | curl -fsS http://127.0.0.1:5080/sessions -H 'Content-Type: application/json' --data-binary @- \
  | python3 -c 'import json, sys; print(json.load(sys.stdin)["token"])')
npx wscat -c ws://127.0.0.1:5080/ws/battles/1 -H "Authorization: Bearer $TOKEN"
```

Для второго агента используйте `AGENT_LOGIN=bob` и его пароль. Сервер возвращает HTTP 401 при недействительном токене и 403, если игроку недоступен бой.

### Протокол WebSocket

Сервер отправляет обоим агентам `battleSnapshot` при открытии запроса. `step` совпадает с `snapshot.step`. Во время ожидания игра может обработать до десяти тиков. Ранний ответ исполняется на ближайшем кванте. После двух ответов планировщик публикует следующий запрос. На десятом тике при отсутствии ответа игра освобождает рабочий поток до поступления недостающего пакета.

```json
{
  "type": "battleSnapshot",
  "battleId": 1,
  "step": 100,
  "snapshot": {
    "width": 20,
    "height": 20,
    "step": 100,
    "status": "inProgress",
    "winnerPlayerId": null,
    "ships": [
      {"shipId": 10, "playerId": 1, "position": {"x": 2, "y": 2}, "direction": 0, "velocity": {"x": 1, "y": 0}, "fuel": 10, "rockets": 3, "isTanker": false, "isActive": true},
      {"shipId": 20, "playerId": 2, "position": {"x": 10, "y": 2}, "direction": 3.141592653589793, "velocity": {"x": -1, "y": 0}, "fuel": 10, "rockets": 3, "isTanker": false, "isActive": true}
    ],
    "rockets": [],
    "meteorites": []
  }
}
```

Агент отвечает сообщением `orders`. Для пропуска хода отправьте `"orders": []`. У каждого приказа обязательны `shipId` и `kind` (`Move`, `RotateClockwise`, `RotateCounterClockwise`, `Fire` или `Refuel`). Для `Refuel` передайте также `tankerShipId` и `transferAmount`. Идентификатор игрока сервер берёт из сессии. Размер сообщения ограничен 64 КиБ, поддерживаются фрагменты.

```json
{
  "type": "orders",
  "battleId": 1,
  "replyToStep": 100,
  "messageId": "8ae5b362-1b7c-4a14-8cd2-58f8efaba822",
  "orders": [{"shipId": 10, "kind": "Fire"}]
}
```

`replyToStep` указывает номер исходного запроса. Если симуляция уже на тике 110, значение остаётся равным 100. `accepted` подтверждает постановку пакета в очередь или буфер переноса. При `retryLater` повторите отправку с тем же `messageId`. При `rejected` сервер передаёт `reason`, а при ошибке номера снимка также передаёт `expectedReplyToStep`, если запрос открыт.

```json
{
  "type": "ordersReceipt",
  "battleId": 1,
  "replyToStep": 100,
  "messageId": "8ae5b362-1b7c-4a14-8cd2-58f8efaba822",
  "status": "rejected",
  "reason": "closedGeneration",
  "expectedReplyToStep": 110
}
```

О завершении боя сервер сообщает обоим агентам через `battleFinished`. При естественном завершении `status` принимает значение `won` или `draw`, а `reason` равно `natural`. Для досрочного завершения передаётся `stopped`, `replyTimeout` или `faulted`. При ошибке `step` обозначает последнюю завершённую границу, а поля `snapshot` и `winnerPlayerId` равны `null`. Сообщение не требует ответа.

```json
{
  "type": "battleFinished",
  "battleId": 1,
  "step": 110,
  "snapshot": null,
  "status": "faulted",
  "winnerPlayerId": null,
  "reason": "faulted"
}
```

Новое соединение заменяет предыдущее для пары игрока и боя. После переподключения сервер повторяет открытый запрос или сохранённое `battleFinished`. Повторите неподтверждённый пакет с исходными UUID, шагом и списком приказов. `Receiver` вернёт сохранённое `accepted` без повторной постановки приказов, в том числе после завершения боя. Изменение шага или приказов для принятого UUID возвращает `messageIdConflict`.

При переполнении исходящей очереди сервер завершает это соединение. Снимки и подтверждения доступны при переподключении, пока работает процесс сервера.

Проверка с локальным Kestrel

```sh
dotnet test --filter 'FullyQualifiedName~BattleAgentEndpointTests|FullyQualifiedName~ServerApplicationTests'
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
