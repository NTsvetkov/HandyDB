-- Може да се изпълни отново, ако зареждането е било прекъснато.
IF DB_ID('handy_demo') IS NOT NULL BEGIN ALTER DATABASE handy_demo SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE handy_demo; END;
IF DB_ID('shop_demo') IS NOT NULL BEGIN ALTER DATABASE shop_demo SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE shop_demo; END;
IF SUSER_ID('handy_reader') IS NULL CREATE LOGIN handy_reader WITH PASSWORD = 'handy-demo-readonly', CHECK_POLICY = OFF;
IF SUSER_ID('handy_editor') IS NULL CREATE LOGIN handy_editor WITH PASSWORD = 'handy-edit-demo', CHECK_POLICY = OFF;
-- За проба на „Нова база…“.
ALTER SERVER ROLE dbcreator ADD MEMBER handy_editor;
GO
CREATE DATABASE handy_demo COLLATE Cyrillic_General_100_CI_AS;
CREATE DATABASE shop_demo;
GO
USE handy_demo;
SET QUOTED_IDENTIFIER ON;
CREATE USER handy_reader FOR LOGIN handy_reader;
CREATE USER handy_editor FOR LOGIN handy_editor;
ALTER ROLE db_owner ADD MEMBER handy_editor;
GO
CREATE SCHEMA archive;
GO
CREATE TABLE stations (
    id int IDENTITY PRIMARY KEY,
    name nvarchar(60) NOT NULL,
    region varchar(40) NULL
);
INSERT INTO stations (name, region) VALUES (N'София', N'Витоша'), (N'Боровец', N'Рила');

CREATE TABLE measurements (
    id int PRIMARY KEY,
    station_id int NOT NULL REFERENCES stations,
    measured_at datetime2(0) NOT NULL,
    temperature decimal(5,2) NOT NULL,
    sky nvarchar(10) NULL,
    note nvarchar(max) NULL
);
INSERT INTO measurements
SELECT n, 1 + n % 2, DATEADD(hour, n, '2026-01-01T00:00:00'), 14 + n % 19 + 0.25, CHOOSE(1 + n % 3, N'ясно', N'облачно', N'дъжд'),
    CASE n % 3 WHEN 0 THEN NULL WHEN 1 THEN N'' ELSE N'NULL' END
FROM (SELECT TOP 2505 CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int) n FROM sys.all_columns a CROSS JOIN sys.all_columns b) numbers;

CREATE TABLE [Видове стойности] (
    [Id] uniqueidentifier PRIMARY KEY, active bit, day date, moment datetime, precise datetime2, at time(3), zoned datetimeoffset(0), amount decimal(38,10),
    price money, ratio float, small real, code char(4), old_text text, raw varbinary(50), settings xml, place geography, node hierarchyid, anything sql_variant,
    version rowversion, total AS (price * 2)
);
INSERT INTO [Видове стойности] ([Id], active, day, moment, precise, at, zoned, amount, price, ratio, small, code, old_text, raw, settings, place, node, anything)
VALUES ('00000000-0000-0000-0000-00000000000a', 1, '2026-12-26', '2026-12-26T09:05:03.123', '2026-12-26T09:05:03.1234567', '08:30:00.5',
    '2026-12-26T09:05:03+02:00', 1234567890123456789012345678.0123456789, 12.5, 0.1, 21.1, 'ab', N'Стар текст', 0x0102, N'<език>bg</език>',
    geography::Point(42.7, 23.3, 4326), '/1/2/', CAST(CAST('2026-01-02' AS date) AS sql_variant)),
    ('00000000-0000-0000-0000-00000000000b', 0, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, 15);

CREATE TABLE notes (
    id int IDENTITY PRIMARY KEY,
    station_id int NULL REFERENCES stations,
    written_at datetime2(0) NOT NULL DEFAULT SYSDATETIME(),
    note nvarchar(max) NULL,
    token uniqueidentifier NOT NULL DEFAULT NEWID(),
    length AS (LEN(note))
);
INSERT INTO notes (station_id, note) VALUES (1, N'Примерна бележка'), (2, NULL);
CREATE TABLE unkeyed_notes (note nvarchar(200));
INSERT INTO unkeyed_notes VALUES (N'Няма ключ');
CREATE TABLE archive.measurements (id bigint PRIMARY KEY, note nvarchar(80));
INSERT INTO archive.measurements VALUES (1, N'От друга схема');
GO
CREATE VIEW warm AS SELECT * FROM measurements WHERE temperature > 25;
GO
GRANT SELECT ON SCHEMA::dbo TO handy_reader;
GRANT SELECT ON SCHEMA::archive TO handy_reader;
GO
USE shop_demo;
CREATE USER handy_reader FOR LOGIN handy_reader;
CREATE USER handy_editor FOR LOGIN handy_editor;
ALTER ROLE db_owner ADD MEMBER handy_editor;
CREATE TABLE products (id int PRIMARY KEY, name nvarchar(100) NOT NULL, price decimal(10,2));
INSERT INTO products VALUES (1, N'Термометър', 18.90), (2, N'Барометър', 45.00);
GRANT SELECT ON products TO handy_reader;
GO
