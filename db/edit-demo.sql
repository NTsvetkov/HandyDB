CREATE DATABASE handy_edit_demo CHARACTER SET utf8mb4;
USE handy_edit_demo;

CREATE TABLE readings (
    id INT PRIMARY KEY AUTO_INCREMENT,
    station VARCHAR(40) NOT NULL,
    temperature DECIMAL(5,2) DEFAULT 20.00,
    note TEXT
) ENGINE=InnoDB;
INSERT INTO readings (station, temperature, note)
VALUES ('София', 21.25, 'Примерен ред'), ('Боровец', 17.50, NULL);

CREATE TABLE station_notes (
    station_id INT NOT NULL,
    note_id INT NOT NULL,
    note VARCHAR(100),
    PRIMARY KEY (station_id, note_id)
) ENGINE=InnoDB;
INSERT INTO station_notes VALUES (1, 1, 'Първи'), (1, 2, 'Втори'), (2, 1, 'Боровец');

CREATE TABLE unkeyed_notes (note VARCHAR(100)) ENGINE=InnoDB;
INSERT INTO unkeyed_notes VALUES ('Тази таблица е само за четене');

CREATE TABLE old_notes (
    id INT PRIMARY KEY AUTO_INCREMENT,
    note VARCHAR(100)
) ENGINE=MyISAM;
INSERT INTO old_notes (note) VALUES ('Таблица MyISAM'), ('За проба на смяната на типа');

CREATE USER 'handy_editor'@'%' IDENTIFIED BY 'handy-edit-demo';
GRANT SELECT, INSERT, UPDATE, DELETE, ALTER, CREATE, DROP, INDEX, REFERENCES, TRIGGER, CREATE VIEW, SHOW VIEW ON handy_edit_demo.* TO 'handy_editor'@'%';
