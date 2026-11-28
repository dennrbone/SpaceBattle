Доработай ядро и сервер SpaceBattle перед финальной проверкой ТЗ №1.
Прочитай AGENTS.md, BACKLOG.md, docs/DECISIONS.md и ТЗ №1. Начни отдельную
ветку от актуальной main. Коммит, push и PR я сделаю сам. Существующие
публичные контракты (SpaceBattleServer, Battle, BattleConfig, ICommand
с void Execute(), IGameItem с GetValue/SetValue) сохрани совместимыми, где
это не противоречит правкам ниже. Файл docs/prompts/001-repository-init.md
не меняй.

1. Исправь проблемы в механике боя и памяти скоупа:
   - В BattleScope замени Dictionary для кеша команд ruleCommands на
     ConditionalWeakTable<IGameItem, Dictionary<string, ICommand>>, чтобы
     удалённые ракеты и метеориты не оставались в памяти до конца боя.
   - При движении ракет и метеоритов в AdvanceStep проверяй попадания
     не только в конечной клетке, но и по промежуточным клеткам за шаг
     в порядке движения до первого попадания (при попадании ракета
     удаляется в этой точке). Добавь в BattleConfig флаг AllowFriendlyFire,
     зафиксируй значение по умолчанию в docs/DECISIONS.md и проверь тестами
     оба режима и попадание ракеты со скоростью 2 по цели на расстоянии 1.
   - Доработай отскок кораблей (Bounce): при попутном столкновении или
     столкновении у границы поля два активных корабля не должны оставаться
     в одной клетке. Убери пустой catch (OutsideBattlefieldException) {}.
     Меняй направление через адаптер IRotatableObject, а не через прямое
     ship.Item.SetValue. Правило разведения зафиксируй в docs/DECISIONS.md
     и проверь тестами оба сложных случая.
   - Убери поле lastSpawnedRocket в Battle. Выполнение правила Fire должно
     быть атомарным: если в макрокоманде Fire операция после FireRocket
     завершается ошибкой, ракета не должна остаться в бою, а боезапас
     должен восстановиться. Проверь это тестом с обратным порядком в JSON.
   - Вынеси CalculateVelocity из Ship в отдельный класс стратегии, чтобы
     Rocket, Meteorite и IoC не зависели от Ship. Убери накопление ошибки
     double при поворотах и отскоках за счёт дискретного целочисленного
     счётчика шагов поворота по модулю числа направлений (4000 поворотов
     на π/2 должны точно возвращать исходное направление), сохранив точный
     расчёт для произвольных начальных векторов скорости в Battle.AddShip.

2. Доработай надёжность и подбор в SpaceBattleServer:
   - В ExecuteBattleTurn оберни вызов DecideOrders в обработку ошибок
     и проверку на null: сбой программы во время боя не должен ронять сервер,
     такой ход отклоняется с увеличением RejectedOrders.
   - В StartBattle проверяй Succeeded у обоих запусков; если вторая программа
     не запустилась, освободи первую сессию через Dispose() и выброси
     InvalidOperationException.
   - Сделай CountPreviousMatches симметричным для обеих сторон пары.
   - После DeclineProposal запоминай отклонённую пару в рамках текущих
     активных заявок: если есть другие совместимые кандидаты, подбор должен
     выбирать ещё не отклонённую пару вместо повторения той же самой; если
     других пар нет, повторное предложение остаётся возможным. Проверь
     случай с тремя игроками после отказа.

3. Убери жёсткие привязки в ядре боя, генераторе и сервере по ТЗ №1:
   - Убери switch по BattleOrderKind из Battle.ProcessNextCommand():
     разрешай обработку приказа через BattleScope по ключу и обрабатывай
     бизнес-отказы единообразно без отдельных веток catch под каждую команду.
   - Убери Battlefield из Move: Move должен принимать только IMovingObject
     и выполнять перемещение. Проверку границ поля вынеси в стратегию
     IMovingObject.Position.Set в скоупе боя. Обнови прямой тест Move
     в BattleTests.cs и добавь тест подмены стратегии границ без правки Move.
   - Доработай tools/SpaceBattle.AdapterGenerator/AdapterSourceGenerator.cs:
     поддержи команды с несколькими параметрами-адаптерами (args[0], args[1]
     и т.д.) и глобальный атрибут [assembly: Dependency(typeof(IContract),
     "PropertyName", typeof(TStrategy))], чтобы IMovingObject.Velocity
     регистрировался генератором без ручной строки в BattleScope.cs.
   - Переведи CheckFuel, BurnFuel, ConsumeRocket и TransferFuel на узкие
     интерфейсы с [GenerateAdapter] и [GenerateCommand]. Убери прямой доступ
     через nameof(Ship.Fuel), nameof(Ship.Rockets) и ручные регистрации этих
     команд из BattleScope.cs.
   - В BattleScope разреши перезапись регистрации в том же скоупе
     (factories[key] = factory). Сделай общий загрузчик JSON-правил с проверкой
     операций по текущему скоупу для Movement, Fire, RotateClockwise,
     RotateCounterClockwise, StraightMove и Collisions.Ship. Добавь в BattleConfig
     настройку JSON-правил и строковый ключ правила столкновений (сохранив
     ShipCollisionBehavior как готовый выбор). Вынеси Destroy и Bounce
     из приватных методов Battle в отдельные команды ICommand. Проверь тестами
     добавление расхода топлива к повороту через JSON и подключение своей
     стратегии столкновений без правки Battle.cs.
   - Вынеси расчёт рейтинга (IRatingCalculator с реализацией по умолчанию
     EloRatingCalculator) и правило разрыва рейтингов (IRatingGapPolicy)
     из SpaceBattleServer через опциональные параметры конструктора и проверь
     подмену расчёта рейтинга тестом.

4. Обнови документацию по AGENTS.md:
   - В BACKLOG.md добавь задачу этих доработок со счётчиками файлов и приведи
     счётчики первых двух задач ядра в таблице к итоговым значениям по правилу
     подсчёта из начала файла.
   - В docs/DECISIONS.md пометь устаревшие решения, заменённые позже, и запиши
     новые принятые решения с датой.
   - Сохрани полный текст этого промпта в docs/prompts/ под следующим номером.
   - При необходимости обнови README.md.

Запусти dotnet restore, dotnet build, dotnet test с Cobertura,
python3 .github/scripts/check_coverage.py и
python3 -B -m unittest discover -s .github/scripts.
Нужно 100% строк и 100% веток отдельно для src/SpaceBattle.Core
и tools/SpaceBattle.AdapterGenerator без ослабления проверок CI.
В конце напиши число тестов, покрытие строк и веток по обоим проектам
и фактические счётчики файлов.
