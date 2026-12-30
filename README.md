# Loggepector

## SQL через MCP

Откройте раунд, включите MCP в главном окне и подключите клиент к `http://127.0.0.1:4243/mcp`.
Авторизации нет. Пока сервер включён, локальные программы могут читать логи и ckey игроков.
Используйте только доверенные клиенты и запросы.

1. Получите идентификатор `round` через `get_round`.
2. Передайте его в `get_schema` вместе с нужным `scope`. Ответ содержит столбцы, имена тегов и идентификатор снимка.
3. Вызовите `query_sql` с теми же `round`, `scope` и строкой `sql`. Чтобы сохранить прежний состав строк, передайте ещё и `snapshot`. Без него используется текущее состояние окна.

| scope | Какие строки попадают в базу |
| --- | --- |
| `round` | Весь раунд. Можно сопоставлять `selected` и `filtered` с полным журналом |
| `filtered` | Только результат фильтрации в окне |
| `selected` | Только выделенные записи |

По умолчанию используется `round`. Область действует на один SQL-вызов. Остальные инструменты MCP работают независимо.
Сервис хранит один снимок. Новый снимок заменяет предыдущий. После смены раунда вызовите `get_round` заново.
Таблица `players` строится из записей MISC в выбранной области, поэтому при ограничении выборки она может быть пустой.

### Разобрать только выделенные записи

Передайте `scope=selected`. Для текущих фильтров используйте `scope=filtered`.

```sql
SELECT id, "timestamp", type, actor, tags['Action'] AS action, message
FROM logs
ORDER BY id
LIMIT 50
```

### Кто был рядом с СМО

Передайте `scope=round`. Запрос ищет события других персонажей на том же уровне в пределах семи тайлов по каждой оси и пяти секунд от события СМО.

```sql
SELECT c.id AS cmo_event, p.id, p."timestamp", p.actor, p.area,
       greatest(abs(p.x - c.x), abs(p.y - c.y)) AS tiles
FROM positions c
JOIN positions p ON p.z = c.z AND p.actor <> c.actor
    AND p."timestamp" BETWEEN c."timestamp" - INTERVAL 5 SECOND
                          AND c."timestamp" + INTERVAL 5 SECOND
    AND abs(p.x - c.x) <= 7 AND abs(p.y - c.y) <= 7
WHERE c.actor IN (SELECT character_name FROM players WHERE job = 'Chief Medical Officer')
ORDER BY c.id, p.id
LIMIT 50
```

Для поиска вокруг выделенных событий замените условие WHERE на `WHERE c.id IN (SELECT id FROM selected)`, сохранив `scope=round`.
В `positions` попадают только события с распознанным Actor и координатами. Координаты события не гарантируют, что персонаж видел происходящее.

Один вызов выполняет один SELECT. Ответ ограничен 200 строками и 48 000 символами данных. При `truncated=true` выбирайте меньше столбцов или используйте стабильный ORDER BY с LIMIT и OFFSET на том же снимке.
