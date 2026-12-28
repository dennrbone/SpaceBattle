# Space Battle

Учебный серверный проект по объектно-ориентированному анализу и проектированию на C#/.NET (ТЗ №1). Включает однопоточное ядро боя с очередью приказов, кодогенерацию адаптеров и регистраций IoC, конфигурируемые правила движения и столкновений, регистрацию игроков, проверку и изолированный запуск C#/.NET-программ, рейтинговый подбор с правом отказа, пересчёт рейтинга Elo, историю встреч, наблюдение за боем и сквозной сценарный тест. В ТЗ №2 добавлены многопоточный планировщик, обмен с агентами по WebSocket, сохранение и перенос боя между узлами. [Задачи и критерии готовности](BACKLOG.md)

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

Агент отвечает сообщением `orders`. Для пропуска хода отправьте `"orders": []`. У каждого приказа обязательны `shipId` и строковый `kind` (по умолчанию `Move`, `RotateClockwise`, `RotateCounterClockwise`, `Fire` или `Refuel`). Для `Refuel` передайте также `tankerShipId` и `transferAmount`. Дополнительные типы приказов могут принимать JSON-поле `parameters`. Сервер берёт игрока из сессии и проверяет каждый приказ по регистрациям боя. Неизвестный тип или недопустимые параметры дают `rejected` с причиной `invalidOrder` для всего пакета. Размер сообщения ограничен 64 КиБ, поддерживаются фрагменты.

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

При переполнении исходящей очереди сервер завершает это соединение. При запуске с каталогом данных снимки и подтверждения восстанавливаются после перезапуска процесса.

Проверка с локальным Kestrel

```sh
dotnet test --filter 'FullyQualifiedName~BattleAgentEndpointTests|FullyQualifiedName~ServerApplicationTests'
```

[Методика и результаты нагрузочного теста с Kestrel и планировщиком](docs/WEBSOCKET_LOAD.md).

## ТЗ №2. Сохранение и перенос боя

Для двух узлов задайте разные `NodeId`, порты и постоянные каталоги данных. Один каталог обслуживается одним процессом. Список игроков на обоих узлах должен совпадать по идентификаторам и логинам. По умолчанию это `1 = alice` и `2 = bob`. Для своего списка задайте `BattleServer__Players__1__Login`, `BattleServer__Players__1__Password` и аналогичные параметры для следующих последовательных ID. Принимающий узел проверяет соответствие игроков перед переносом.

### Запуск двух узлов

Соберите проект командой `dotnet build`. В каждом терминале из корня репозитория введите пароли и два независимых секрета длиной от 32 символов. Используйте один и тот же секрет связи на обоих узлах. Секреты управления могут различаться.

```sh
read -rs BattleServer__AlicePassword
read -rs BattleServer__BobPassword
read -rs BattleServer__ManagementToken
read -rs SPACEBATTLE_LINK_TOKEN
export BattleServer__AlicePassword BattleServer__BobPassword BattleServer__ManagementToken
```

Первый узел запускает демонстрационный бой №1. Пока он запущен, выполните вторую команду в другом терминале.

```sh
BattleServer__Peers__1__Token="$SPACEBATTLE_LINK_TOKEN" \
dotnet run --no-build --project src/SpaceBattle.Server -- \
  --BattleServer:NodeId=0 --BattleServer:Port=5080 --BattleServer:Demo=true \
  --BattleServer:DataDirectory="$HOME/SpaceBattleState/node-0" \
  --BattleServer:Peers:1:Address=http://127.0.0.1:5081
```

```sh
BattleServer__Peers__0__Token="$SPACEBATTLE_LINK_TOKEN" \
dotnet run --no-build --project src/SpaceBattle.Server -- \
  --BattleServer:NodeId=1 --BattleServer:Port=5081 \
  --BattleServer:DataDirectory="$HOME/SpaceBattleState/node-1" \
  --BattleServer:Peers:0:Address=http://127.0.0.1:5080
```

Для связи вне loopback настройте HTTPS с `BattleServer:CertificatePath` и `BattleServer__CertificatePassword` либо завершайте TLS на доверенном прокси. Укажите адрес агента через `BattleServer:Peers:<NodeId>:AgentAddress`, если он отличается от адреса межсерверного обмена. Параметр `ReplyTimeoutMs` задаёт положительный тайм-аут после десяти тиков. По умолчанию ожидание бессрочно.

### Создание, сохранение и восстановление

Операции `/control` требуют секрет управления. Токены от `/sessions` дают доступ к агентскому WebSocket. Для нового боя выберите положительный ID, у которого `BattleId >> 20` равен ID создающего узла. Например, узел 0 может создать бой 2, узел 1 — бой 1048577. После переноса идентификатор остаётся прежним.

В терминале, где задан секрет первого узла, можно запустить дополнительный бой и сохранить его.

```sh
curl -fsS -X POST http://127.0.0.1:5080/control/battles/2 \
  -H "Authorization: Bearer $BattleServer__ManagementToken" \
  -H 'Content-Type: application/json' --data-binary @- <<'JSON'
{
  "player1Id": 1,
  "player2Id": 2,
  "config": {
    "width": 20,
    "height": 20,
    "initialShips": [
      {"shipId": 10, "playerId": 1, "position": {"x": 2, "y": 2}, "direction": 0, "fuel": 10},
      {"shipId": 20, "playerId": 2, "position": {"x": 10, "y": 2}, "direction": 3.141592653589793, "fuel": 10}
    ]
  }
}
JSON
curl -fsS -X POST http://127.0.0.1:5080/control/battles/2/save \
  -H "Authorization: Bearer $BattleServer__ManagementToken"
```

Ответ `/save` содержит полный версионированный снимок JSON. Сервер также делает контрольные снимки при переносе, штатной остановке и периодической компактизации журнала. Полный снимок и каждая запись прогресса сохраняются через временный файл, сброс на диск и атомарное переименование. Записи в каталоге `<BattleId>.progress` содержат новые принятые пакеты, события и изменившееся состояние симуляции. Компактизация удаляет записи, учтённые в опубликованном на диске полном снимке.

Сервер отправляет `accepted` после записи пакета. Новый `battleSnapshot` или `battleFinished` он отправляет после фиксации соответствующего результата. При аварийном завершении следующий запуск загружает полный снимок, применяет последующие записи по порядку и исполняет оставшуюся очередь. Уже зафиксированные изменения входят в восстановленное состояние. Незавершённое вычисление, ещё недоступное агентам, может быть выполнено заново.

Для восстановления повторите команду запуска с тем же `NodeId` и `DataDirectory`. Узел загружает собственные бои, незавершённые переносы и маршруты переподключения. При ошибке проверки файлы сохраняются, а бой недоступен до восстановления корректного журнала. Стратегии, добавленные через каталог хоста, должны иметь одинаковые версионированные ключи и реализации на каждом принимающем узле.

Заголовок ответа `X-SpaceBattle-Written-Bytes` показывает объём успешно записанных файлов снимков и прогресса с запуска узла. Это счётчик байтов приложения для замеров, включая сериализацию с контрольной суммой.

### Ошибки сохранения

При сбое хранилища сервер повторяет фоновую запись с задержкой от 50 до 800 мс. Если исключение выбросил пользовательский кодек, сервер даёт ему до трёх повторов через 50, 100 и 200 мс. Для входящего пакета повтор инициирует агент с тем же `messageId`. Новое состояние и подтверждение становятся доступны только после записи.

При отсутствии кодека, некорректном формате или исчерпании попыток сервер приостанавливает только этот бой. Новые пакеты получают `retryLater`, прежние подтверждения сохраняются. Ручное сохранение и перенос приостановленного боя отклоняются. В журнале `SpaceBattle.Server.BattleMigration` ищите `Retry pending` и `suspended` по номеру боя. Для ошибок сериализации указаны шаг, причина и известные сведения о свойстве и кодеке. Текст исключения пользовательского кода не выводится.

Остановите узел, исправьте кодек или его регистрацию и перезапустите с прежними `NodeId` и `DataDirectory`. Сохраните совместимость с уже записанными версиями. Оставьте на месте и файл `<BattleId>.json`, и каталог `<BattleId>.progress`. Сервер восстановит подтверждённые пакеты и продолжит с последней успешной записи.

### Перенос боя

Запрос выполните на текущем владельце. Сохраните UUID для проверки статуса и безопасного повтора.

```sh
TRANSFER_ID=$(python3 -c 'import uuid; print(uuid.uuid4())')
curl -fsS -X POST http://127.0.0.1:5080/control/battles/1/transfer \
  -H "Authorization: Bearer $BattleServer__ManagementToken" \
  -H 'Content-Type: application/json' \
  -d "{\"target\":1,\"transferId\":\"$TRANSFER_ID\"}"
curl -fsS "http://127.0.0.1:5080/control/battles/1/transfers/$TRANSFER_ID" \
  -H "Authorization: Bearer $BattleServer__ManagementToken"
```

- `Preparing` и `Staged` означают, что перенос готовится. Исходный сервер приостанавливает исполнение и принимает пакеты в буфер до финальной границы.
- `Aborted` означает, что исходный сервер сохранил владение. Для новой попытки нужен новый UUID.
- `Released` означает, что исходный сервер отказался от владения и сверяет статус с принимающим. Тот же UUID можно передать повторно. При потере связи бой остаётся недоступным для исполнения на исходном узле до сверки.
- `Committed` означает, что принимающий узел подтвердил владение. Команда переноса обратно выполняется на нём с новым UUID.

Агент получает `{"type":"battleMoved","battleId":1,"reconnect":"ws://127.0.0.1:5081/ws/battles/1"}`. Получите новую сессию через `/sessions` на указанном узле, подключитесь и повторите пакет с исходными `MessageId`, `replyToStep` и приказами. Если соединение оборвалось до уведомления, переподключение к прежнему адресу после подтверждения вернёт `battleMoved`. Открытый запрос и принятые подтверждения восстанавливаются. Например, при паузе на тике 110 агент по-прежнему отвечает на снимок 100.

Гарантия владения рассчитана на перезапуски процессов с сохранёнными локальными журналами и уникальными `NodeId`. При недоступности принимающего узла после `Released` требуется восстановить связь или тот же узел с его журналом. Доступность сохранения и публикации зависит от диска узла. Запись пакета занимает объём текущих изменений, а периодический полный снимок включает накопленную историю. Во время восстановления по журналу заново выполняются только изменения, которые ещё не были зафиксированы и опубликованы.

```sh
dotnet test --filter 'FullyQualifiedName~GameStateTests|FullyQualifiedName~BattleStoreTests|FullyQualifiedName~BattleCrashRecoveryTests|FullyQualifiedName~MigrationComponentTests|FullyQualifiedName~BattleMigrationIntegrationTests'
dotnet test -c Release --filter FullyQualifiedName~BattleMigrationLoadTests --logger 'console;verbosity=detailed'
```

[Сравнение нагрузочных прогонов](docs/DECISIONS.md#сравнение-нагрузочных-прогонов).

## Как добавить правило и приказ (OCP)

Пример из [OcpOrderTests](tests/SpaceBattle.UnitTests/OcpOrderTests.cs) работает только в боях с указанным родительским Scope. В стандартной поставке `DoubleMove` отсутствует.

```csharp
using System.Collections.Immutable;
using SpaceBattle.Core;

var parent = new BattleScopeParent("double-move/1", scope =>
{
    scope.RegisterRule(new("DoubleMove", _ => """["Commands.Move","Commands.Move"]""")
    {
        Allowed = ["Commands.Move", "Commands.BurnFuel"],
        Required = ImmutableDictionary<string, int>.Empty.Add("Commands.Move", 2)
    });
    scope.RegisterOrder(new("DoubleMove", "DoubleMove"));
});
var config = new BattleConfig
{
    MovementFuelCost = 1,
    InitialShips = [new(10, 1, new(2, 1), 0, 5), new(20, 2, new(1, 8), 0, 5)]
}.WithRulesJson("""
    {"Movement":["Commands.Move"],
     "DoubleMove":["Commands.Move","Commands.BurnFuel","Commands.Move"]}
    """);
var battle = new Battle(parent, config);
battle.Submit(new BattleOrder(1, 10, "DoubleMove"));
var result = battle.ProcessNextCommand(); // корабль 10: (4, 1), топливо 4
```

- `WithRulesJson` заменяет `RuleConfigs` словарём JSON-массивов в прежнем строковом формате. Пропущенные правила получают значения по умолчанию. `MovementJson` имеет приоритет для `Movement`. Общая фабрика читает локальный `<правило>.config`; каждый вызов создаёт новый макрос и новые операции в порядке массива.
- Совместимость задайте со стороны правила (`Allowed`) или команды (`[GenerateCommand]` и один или несколько `[CompatibleRule("...")]`). Для генератора подключите `SpaceBattle.AdapterGenerator` как анализатор и вызовите `GeneratedRegistrations.Register(scope)` внутри своего модуля. Альтернатива — `scope.RegisterCommand` с фабрикой, правилами, зависимостями и типами аргументов. `Required` задаёт точные количества; `Validate` позволяет проверить дополнительные ограничения. Несовместимость, отсутствие зависимости и ошибки сигнатуры обнаруживаются при создании боя.
- Приказ связывает идентификатор с правилом. Для дополнительных данных задайте `Arguments`, чистую проверку `Accepts`, привязку объектов и параметров `Bind`, проверку состояния `Validate` и при необходимости `Execute`. Пример с числовым параметром — `TypedOrderParametersAndCustomCommandSurviveRestoration`. Для собственных типов аргументов зарегистрируйте `RegisterParameter<T>` с преобразованием в поддерживаемое `SerializedValue` значение и обратно.
- Передайте `parent` в `SpaceBattle.Server.Program.Build(args, scopeParent: parent)` на каждом узле. Версия должна однозначно обозначать один и тот же набор расширений. В пакете `orders` отправьте `{"shipId":10,"kind":"DoubleMove"}`. Для обычного боя без расширения используйте стандартный родительский Scope и уберите ключ `DoubleMove` из JSON.

### Совместимость приказов и снимков

`BattleOrder.Kind` и `AgentOrder.Kind` имеют тип `OrderIdentifier`. Сравнения с `BattleOrderKind.Move` и `"Move"` работают в обе стороны без учёта регистра. Свойство `Value` и строка `kind` в JSON сохраняют исходное написание. Для повторного пакета с тем же `MessageId` допустима смена регистра идентификатора. Изменение другого поля приказа или порядка приказов вызывает конфликт.

```csharp
var order = BattleOrder.Move(1, 10);
bool isMove = order.Kind == BattleOrderKind.Move && "move" == order.Kind;
if (order.Kind.StandardKind is BattleOrderKind kind)
{
    // Здесь kind можно передать в код, который ожидает enum.
}
```

Для старого `switch` используйте `switch (order.Kind.StandardKind)` и обработайте `case null` для расширений. У `DoubleMove` нет значения в enum, поэтому неявного преобразования из `Kind` в `BattleOrderKind` нет. Программы игроков нужно перекомпилировать.

Для переносимых команд укажите типы аргументов в `RegisterCommand` или через генератор. Регистрируйте кодек один раз на объявленный тип. Например, два параметра `FuelAmount` с именем кодека `amount` получат ключи `amount` и `amount#1`. Ключи вычисляются по сигнатуре без учёта игровых объектов. Порядок свойств JSON значения не имеет. Старый ключ `transferAmount` для заправки сохранён.

Для защиты запустите проверки изоляции трёх конфигураций, совместимости, отката второго перемещения, FIFO и UUID, WebSocket, переноса между потоками и двумя Kestrel-серверами:

```sh
dotnet test --filter "FullyQualifiedName~OcpRuleTests|FullyQualifiedName~OcpOrderTests|FullyQualifiedName~OrderIdentifierTests|FullyQualifiedName~ParameterCodecTests|FullyQualifiedName~RepeatedParametersRetain|FullyQualifiedName~DoubleMove|FullyQualifiedName~RestartFinishesAnInterruptedTransfer|FullyQualifiedName~AdapterGeneratorTests"
```

## Как сохранить дополнительное свойство GameItem

В команде вызовите `item.SetValue("Signal", 42)` на полученном `IGameItem`. В макрокоманде пишите в переданный буфер: при ошибке следующей операции откатится и создание нового ключа. Для `int`, `long`, конечного `double`, `bool`, `string`, `Vector2D`, `PendingRocket` и `FuelTransferRequest` отдельная настройка не нужна. Выбирайте непустые имена, которые не совпадают со стандартными полями объекта и другими ключами даже без учёта регистра.

Для собственного типа зарегистрируйте преобразование в поддерживаемое значение и обратно. Например, для `public readonly record struct Beacon(int Channel)`:

```csharp
var parent = new BattleScopeParent("beacons/1", scope =>
{
    scope.RegisterParameter<Beacon>("beacon", b => b.Channel,
        value => new Beacon((int)value), version: "1");
    scope.RegisterTransientProperty("LocalSensor");
});
// В команде: item.SetValue("Destination", new Beacon(7));
```

Передайте `parent` в `new Battle(parent, config)` или `Program.Build(args, scopeParent: parent)` на каждом узле. Кодек выбирается по точному типу значения. Пара `propertyTypeId` (по умолчанию имя кодека) и `version` (по умолчанию `"1"`) должна однозначно задавать формат. Если имена параметров команд повторяются, укажите разные `propertyTypeId`. При несовместимом изменении обновите версию. Кодеки должны быть потокобезопасными и проверять входные данные. Для транзакций используйте неизменяемые значения и заменяйте их через `SetValue`.

`LocalSensor` исключён из снимков и сохраняемого журнала. Получайте такие зависимости через IoC на узле исполнения. Неизвестный тип вызывает ошибку сохранения с именем свойства. Если кодек отсутствует на принимающем узле или версия не подходит, перенос прерывается до смены владельца. Старые снимки без `properties` читаются как прежде. Дополнительные свойства входят в состояние сервера; формат сообщений игрокам сохранён. Примеры: [тесты сериализации](tests/SpaceBattle.UnitTests/GameItemSerializationTests.cs) и [перенос между узлами](tests/SpaceBattle.UnitTests/MigrationComponentTests.cs).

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
