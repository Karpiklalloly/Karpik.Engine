---
status: completed
complexity: medium
complexity_source: auto
development_mode: tdd
source_design: ../.agents/workflow/modding-network-admission/03-design.md
design_revision: 2
plan_revision: 1
approved_plan_revision: 1
approved_design_revision: 2
---

# Закрыть несовпадение wire-схем при сетевом допуске

## Purpose / Big Picture

Исправить замечания ревью `3aded7f` на текущей ветке. Для клиента с маркером сервер всегда проверяет базовый контракт обмена и агрегат `wire` (схему сетевых полей модов), даже при пустом обязательном наборе. LiteNetLib-хосты без Modding участвуют с пустым снимком и `wire=0`. Клиент без маркера допускается без обмена, только если обязательный набор пуст. Клиент с маркером не откатывается молча при разговоре со старым сервером. Форматы кадров, базовый handshake и межмодульные границы не меняются. Эти правила самодостаточны и заменяют прежнее «пустой набор — без сравнений».

## Progress

- [x] (2026-12-05) Разрешены противоречия о пустом наборе и хостах без Modding.
- [x] T1: Зафиксировать поведение допуска в коде и документации.
- [x] T2: Восстановить время жизни legacy-данных отключения.
- [x] T3: Вынести захват Debug-проекции с потока симуляции.
- [x] T4: Заменить повторный поиск записей одним проходом.
- [x] Полный Release-прогон Runner: 1058 passed, 1 Windows-only skip.

## Surprises & Discoveries

- Предыдущая прямая сборка CoinRush остановилась до компиляции из-за неразрешённого SDK `Karpik.Engine.Sdk` (MSB4236). Интеграция допуска проверяется в существующем сетевом тестовом проекте через настоящие `Init`, без зависимости от шаблона.
- Runner предоставляет `MainThreadScheduler`, поэтому файловая работа в Debug уходит на worker, а сборка/активация ECS остаётся на владельце. Standalone-вызов без scheduler сохраняет синхронный маршрут; общего сетевого пумпа Runner у него нет.

## Decision Log

- 2026-12-05: D1 — сверять `wire` и ревизию обмена для всех capable-клиентов; D2 — пустой запрос/политика вместо отсутствия обмена у современных LiteNetLib-хостов без Modding. Старый handshake без изменений.

## Outcomes & Retrospective

T1–T2: семь ожидаемых падений до исправления (пустой набор, реальные Init и legacy disconnect); сетевой Release после исправления — 69/69. T3–T4: целевой Debug — 61/61, включая сценарий с `MainThreadScheduler`, отмену кандидата и проверку нулевых аллокаций компаратора. Вынос файлового чтения на worker подтверждён по коду, без измерения thread affinity отдельным runtime probe.

## Context and Orientation

Контракт и снимок — `Modules/Shared/Network.Shared/Network.Shared.Core/{NetworkAdmissionState,AdmissionCodec}.cs`. Стороны настраивают допуск до `Start`/`Connect` в `Modules/Server/Network.Server/Network.Server.LiteNetLib/Systems/UpdateSystem.cs` и `Modules/Client/Network.Client/Network.Client.LiteNetLib/Systems/InitNetworkClientSystem.cs`. Транспорт — `Modules/Shared/Network.Shared.LiteNetLib/LiteNetLibNetworkManager.cs`. Политика и подготовка — `Modules/Shared/Modding/Modding.Lua/{LuaModAdmissionPolicy,LuaSimulationPreparation,LuaSourceCapture}.cs`. Публичный контракт — `docs/02_ADR/mod-session-admission.md` и `docs/modules/modding/mod-admission.md`.

## Real-Time Assessment

Не добавлять I/O, Lua, аллокации или блокировки в игровой pump. Индекс готовить вместе со снимком, при соединении использовать ограниченный scratch без heap. Проверка дублей и строгий разбор не удаляются. Существующий ReliableOrdered для допуска и игровой fixed dt не менять. Debug-захват выполнять вне владельца симуляции; публикацию снимка — только при активации на владельце. Legacy-данные отключения доступны на время колбэка; ревизионный отложенный путь не удерживает borrowed reader.

## Plan of Work / Milestones

1. **T1 — AC-R1, AC-R2.** Сначала тесты пустой политики (нулевой/ненулевой `wire`, чужая ревизия), legacy и смешанной пары через настоящие client/server `Init`. Снять необоснованный `Accepted` до компаратора, подставить пустой снимок соответствующей стороны только для транспорта, способного взвести допуск. Согласовать ADR и руководство с матрицей. Проверка: сетевой Release-набор.
2. **T2 — AC-R5.** Сначала loopback-проверка доступности legacy `AdditionalData` в колбэке; восстановить прежнее поведение без изменений отложенной доставки и без двойного recycle. Проверка: сетевой Release-набор.
3. **T3 — AC-R3.** В Debug-подготовке захватывать Shared+Client до создания кандидата вне владельца, сверять Shared с подготовленной версией. Наличие обязательных срезов проверять в каждом наблюдении; не ужесточать обычный захват. Проверить Debug-кандидат и сохранение принятого снимка при отмене. Для thread affinity — сфокусированный тест, если её можно наблюдать без добавления production hook; иначе проверка маршрута по коду плюс существующие Debug/Release тесты активации.
4. **T4 — AC-R4.** Опираясь на тесты порядка отказов, заменить повторные сканирования в политике на один проход с подготовленным индексом. Проверить произвольный порядок записей, отсутствие аллокаций, приоритет Missing → Wire → Version/Identity и отсутствие нового GC в idle pump. Это рефакторинг с тестами характеристик, не изменение семантики.

## Concrete Steps / Validation and Acceptance

Из корня репозитория, после соответствующих этапов и в финале:

- `dotnet test tests/Network.Codegen.Tests/Network.Codegen.Tests.csproj -c Release -m:1 -nr:false --no-restore`
- `dotnet test tests/Karpik.Engine.Core.Runner.Tests/Karpik.Engine.Core.Runner.Tests.csproj -c Debug -m:1 -nr:false --no-restore --filter 'FullyQualifiedName~ModAdmission|FullyQualifiedName~DebugSchemaReload'`
- `dotnet test tests/Karpik.Engine.Core.Runner.Tests/Karpik.Engine.Core.Runner.Tests.csproj -c Release -m:1 -nr:false --no-restore`
- `git diff --check`

Ожидания: совпадающий capable-клиент проходит; несовпадающий получает причину; legacy-байты не меняются; реальные хосты одной версии без Modding больше не зависают при смешанном соединении; отклонённый кандидат не публикует снимок. Для поведения фиксировать Red → Green при возможности; не выдавать проверку по коду за тест рантайма.

## Idempotence and Recovery

Прогоны повторяемы. При неудаче не публиковать непроверенное исправление: локализовать и переделать соответствующий этап в текущей ветке, не трогая чужие изменения. Перезапуск транспорта и существующий rollback кандидата не меняются.

## Artifacts and Notes

Ожидаемый итог — проверенный дифф в текущей ветке и результаты проверок в существующем PR или в итоговом сообщении, если публикация недоступна.

## Risks / blockers

Внешнее окружение CoinRush пока не подтверждено. На проверку сетевого контракта в существующем тестовом проекте это не влияет.

## Adjustments

Нет.
