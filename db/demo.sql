CREATE DATABASE handy_demo CHARACTER SET utf8mb4;
USE handy_demo;

CREATE TABLE stations (
    id INT PRIMARY KEY,
    name VARCHAR(60) NOT NULL
);
INSERT INTO stations VALUES (1, 'София'), (2, 'Боровец');

CREATE TABLE measurements (
    id INT PRIMARY KEY,
    station_id INT NOT NULL,
    temperature DECIMAL(5,2) NOT NULL,
    humidity INT NOT NULL,
    note VARCHAR(80),
    INDEX (temperature),
    FOREIGN KEY (station_id) REFERENCES stations(id)
);
INSERT INTO measurements
SELECT seq, 1 + MOD(seq, 2), 14 + MOD(seq, 19) + 0.25, 50 + MOD(seq, 37),
       CASE MOD(seq, 3) WHEN 0 THEN NULL WHEN 1 THEN '' ELSE 'NULL' END
FROM seq_1_to_2505;

-- Public credential for the loopback-only synthetic database.
CREATE USER 'handy_reader'@'%' IDENTIFIED BY 'handy-demo-readonly';
GRANT SELECT ON handy_demo.* TO 'handy_reader'@'%';
