-- Синтетични данни за SQLite. Изпълнява се в празен файл.
CREATE TABLE stations (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    name TEXT NOT NULL,
    region TEXT DEFAULT 'София',
    opened DATE
);
CREATE TABLE measurements (
    id INTEGER PRIMARY KEY,
    station_id INTEGER NOT NULL REFERENCES stations (id) ON DELETE RESTRICT,
    measured_at DATETIME NOT NULL,
    temperature REAL,
    condition VARCHAR(40) COLLATE NOCASE,
    note TEXT
);
CREATE INDEX measurements_station ON measurements (station_id, measured_at DESC);
CREATE TABLE notes (title TEXT, body TEXT, priority INTEGER DEFAULT 1);
CREATE TABLE settings (area TEXT NOT NULL, name TEXT NOT NULL, value, PRIMARY KEY (area, name)) WITHOUT ROWID;
CREATE TABLE "Видове стойности" (
    "Код" INTEGER PRIMARY KEY,
    "Цена" DECIMAL(10,2) CHECK ("Цена" >= 0),
    "Активен" BOOLEAN DEFAULT 1,
    "Свободна",
    "Файл" BLOB,
    "С ДДС" REAL GENERATED ALWAYS AS (round("Цена" * 1.2, 2)) VIRTUAL
);
CREATE TABLE changes (id INTEGER PRIMARY KEY, what TEXT, at DATETIME DEFAULT CURRENT_TIMESTAMP);
CREATE VIEW warm AS SELECT s.name, m.measured_at, m.temperature FROM measurements m JOIN stations s ON s.id = m.station_id WHERE m.temperature > 25;
CREATE TRIGGER stations_renamed AFTER UPDATE OF name ON stations
BEGIN
    INSERT INTO changes (what) VALUES (old.name || ' стана ' || new.name || ';');
END;
INSERT INTO stations (name, region, opened) VALUES ('Витоша', 'София', '2019-05-01'), ('Рожен', 'Смолян', '2020-11-15'), ('Калиакра', 'Добрич', NULL);
WITH RECURSIVE n (i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 2505)
INSERT INTO measurements (id, station_id, measured_at, temperature, condition, note)
SELECT i, 1 + i % 3, datetime('2026-01-01', '+' || i || ' hours'), round(12 + 18 * abs((i * 37 % 200) - 100) / 100.0, 1),
    CASE i % 3 WHEN 0 THEN 'Дъжд' WHEN 1 THEN 'слънце' ELSE 'облаци' END, CASE WHEN i % 3 = 0 THEN NULL ELSE 'Бележка ' || i END
FROM n;
INSERT INTO notes (title, body, priority) VALUES ('Първа', 'Таблица без първичен ключ', 1), ('Първа', 'Таблица без първичен ключ', 1), ('Втора', NULL, 5);
INSERT INTO settings VALUES ('екран', 'тема', 'тъмна'), ('екран', 'редове', 24), ('екран', 'мащаб', 1.25);
INSERT INTO "Видове стойности" ("Код", "Цена", "Активен", "Свободна", "Файл") VALUES
    (1, 10.5, 1, 'текст', x'00FF10'), (2, 0, 0, 42, NULL), (3, NULL, NULL, 0.1, x''), (4, 3, 1, x'CAFE', NULL), (5, 7.25, 1, '1.50', NULL);
