# Новости / Changelog

Текстът под всяка версия влиза и в описанието ѝ в [Releases](https://github.com/NTsvetkov/HandyDB/releases). Handy DB го показва, когато има по-нова версия.
Затова редовете `**Български**` и `**English**` остават точно така.

The text under each version is also used for its description in [Releases](https://github.com/NTsvetkov/HandyDB/releases). Handy DB shows it when there is a newer version,
so the `**Български**` and `**English**` lines must stay exactly as they are.

## Предстои / Unreleased

**Български**

- Размерът на всяка таблица се вижда вдясно от името ѝ в дървото, заедно с индексите. SQLite, Access и Firebird не го дават за отделна таблица.
- Един клик върху таблица показва структурата ѝ в общ таб с наклонено име, който се сменя със следващата таблица. Двоен клик върху таба го задържа, а двоен клик върху таблицата отваря данните както досега. В структурата има и раздел „Информация“.
- В настройките „Клик върху таблица“ може да се смени на „Информация“: тогава един клик показва колона вдясно с информация за връзката, базата, схемата или таблицата. От нея с бутон се отварят и данните, структурата или кодът. Скрива се с бутона „i“ горе и помни ширината си.
- Формата за един ред е втори раздел в същата колона, до „Информация“. F6 и бутонът **Форма** я отварят както досега, а изборът вече важи и за резултатите от SQL. Клик в дървото показва информацията, а връщането в таблицата показва пак формата.
- В таба на връзката има раздели **Променливи** (глобалната стойност и тази за сесията) и **Процеси** (кой е свързан, откъде, с коя база и какво изпълнява). Важи за MySQL, MariaDB, PostgreSQL и SQL Server.
- Ограниченията `CHECK`, например `c = a + b`, са в отделен раздел на структурата. Досега бяха под индексите и лесно се пропускаха.
- Наличните външни ключове са разделени по колони: име, колони, таблица и какво става при изтриване и промяна.
- Бутонът **Заявки** показва всички заявки, които минават в сесията, с времето и грешките им. Списъкът е само в паметта, а в заявка с парола текстовете са скрити.
- При много отворени табове има стрелки за превъртане, а менюто с десен бутон върху таб затваря останалите или всички вдясно.
- Редовете в резултат от SQL заявка се променят и изтриват направо там, с бутона **Редактирай**, F2 или двоен клик. Заявката трябва да е към една таблица и в нея да е първичният ѝ ключ, а когато не може, програмата казва защо.
- **Връзка без SSL** в прозореца на връзката, за MySQL, MariaDB и PostgreSQL сървър на друг компютър, който няма SSL. Досега към такъв сървър не можеше да се влезе. Когато причината е тази, съобщението вече го казва.
- Програмата се отваря със същия размер и на същото място на екрана, както е затворена.
- По-сигурно затваряне: таб или програмата не се затварят, докато записът тече, а за незаписаните промени се пита и когато табът не е отпред.
- Влизане в клетка и излизане без писане не променя стойността ѝ. Празен текст се задава с **Празен текст** от менюто с десен бутон, а NULL остава с Delete.
- По-точен запис на редове в SQLite и PostgreSQL. Таблица в PostgreSQL, която други наследяват с `INHERITS`, е само за четене и редовете се променят в наследниците.
- Копията на PostgreSQL пазят и следващия номер след `RESTART`. Ако копието преди изтриване може да е непълно, програмата пита още веднъж.
- Повредени знаци в .sql файл спират връщането и отварянето му, вместо да се подменят незабелязано.

**English**

- The size of each table, including its indexes, is shown to the right of its name in the tree. SQLite, Access and Firebird do not report it per table.
- One click on a table shows its structure in a shared tab with an italic name, which changes with the next table. Double-click the tab to keep it; a double-click on the table opens the data as before. The structure also has an “Information” section.
- “Clicking a table” in the settings can be switched to “Information”: one click then shows a column on the right with information about the connection, database, schema or table. Buttons in it open the data, the structure or the code. The “i” button at the top hides it, and it remembers its width.
- The form for one row is a second section in the same column, next to “Information”. F6 and the **Form** button open it as before, and it is now remembered for SQL results too. A click in the tree shows the information, and going back to the table shows the form again.
- The tab of a connection has **Variables** (the global value and the one for the session) and **Processes** (who is connected, from where, to which database and what they are running). For MySQL, MariaDB, PostgreSQL and SQL Server.
- `CHECK` constraints such as `c = a + b` have their own section in the structure. They used to be below the indexes and were easy to miss.
- Existing foreign keys are split into columns: name, columns, table, and what happens on delete and update.
- The **Queries** button shows all queries sent during the session, with their time and errors. The list is kept in memory only, and text values are hidden in queries with a password.
- When many tabs are open there are arrows to scroll them, and the right-click menu of a tab closes the others or all to the right.
- Rows in an SQL query result can be changed and deleted right there, with the **Edit** button, F2 or a double-click. The query must read a single table and include its primary key; when editing is not possible, the program says why.
- **Connect without SSL** in the connection window, for a MySQL, MariaDB or PostgreSQL server on another computer that has no SSL. Until now you could not connect to such a server. When this is the reason, the message now says so.
- The program opens with the same size and in the same place on the screen as when it was closed.
- Safer closing: a tab or the program does not close while a save is running, and you are asked about unsaved changes even when the tab is not in front.
- Entering a cell and leaving it without typing does not change its value. Empty text is set with **Empty text** in the right-click menu, and NULL is still set with Delete.
- More precise saving of rows in SQLite and PostgreSQL. A PostgreSQL table that others inherit from with `INHERITS` is read-only, and its rows are changed in the inheriting tables.
- PostgreSQL backups also keep the next number after `RESTART`. If the backup made before a deletion may be incomplete, the program asks once more.
- Damaged characters in a .sql file stop it from being restored or opened, instead of being replaced unnoticed.

## 1.2.0 (2026-12-29)

**Български**

- Щракване върху заглавие подрежда нагоре, после надолу, а третото маха подредбата.
- Равноширок шрифт за данните, като избор в настройките.
- Десен бутон върху избраните клетки ги копира като Markdown, CSV или `INSERT`.
- Същото меню слага в клетките `NULL`, нов UUID или текущата дата и час.
- Отворената връзка се затваря и с бутон до името ѝ или от менюто с десен бутон. Докато програмата се свързва, това се вижда и може да се откаже.
- При прекъсване на връзка с незаписани промени програмата пита за всеки такъв таб, вместо само да откаже.
- Надписът „Само за четене“ горе вдясно вече е бутон, който разрешава и забранява записа в отворената връзка, без да я затваря.
- SQL табът отваря и записва `.sql` файлове от бутона **Файл** или с Ctrl+O и Ctrl+S.
- **Събирай промените** в таблицата: променяш, добавяш и изтриваш колкото искаш редове, а към базата тръгват чак със **Запиши всички**, заедно в една транзакция. При грешка не се записва нищо и програмата отива на реда, който я е предизвикал. Таблиците MyISAM и Aria не могат да отменят записа, затова при тях го няма.
- **Информация за базата**, **схемата**, **таблицата** и **изгледа** в менюто с десен бутон: тип, кодировка, брой редове, размер, ключове и каквото друго дава съответният вид база. За отворена таблица има и бутон над данните.
- **Форма** над таблицата показва избрания ред отстрани, с всички полета едно под друго, и се редактира направо там. Показва се и се скрива и с F6, а се отваря и от менюто с десен бутон, също и за резултат от SQL.
- В структурата на таблица се работи като в електронна таблица: стрелките обикалят клетките, F2, Enter, щракване или писане започват редакция, Enter приема, а Esc връща стойността.
- Заявки с парола при репликация, в низ за връзка или в `SECRET` вече не влизат в историята. Записаните преди това остават, докато не я изчистиш.

**English**

- Clicking a column header sorts up, then down, and the third click removes the sorting.
- Fixed-width font for the data, as a choice in the settings.
- Right-clicking the selected cells copies them as Markdown, CSV or `INSERT`.
- The same menu puts `NULL`, a new UUID or the current date and time in the cells.
- An open connection can also be closed with a button next to its name or from the right-click menu. While the program is connecting, you can see it and cancel.
- When you close a connection with unsaved changes, the program asks about each such tab instead of just refusing.
- The “Read-only” label at the top right is now a button that turns writing on and off for the open connection, without closing it.
- The SQL tab opens and saves `.sql` files, from the **File** button or with Ctrl+O and Ctrl+S.
- **Collect changes** in a table: change, add and delete as many rows as you like, and nothing goes to the database until **Save all**, which writes everything in one transaction. If there is an error, nothing is saved and the program goes to the row that caused it. MyISAM and Aria tables cannot undo a write, so they do not have this.
- **Database**, **schema**, **table** and **view information** in the right-click menu: type, character set, number of rows, size, keys and whatever else that kind of database provides. An open table also has a button above the data.
- **Form** above the table shows the selected row on the side, with all fields one below the other, and you can edit it right there. F6 also shows and hides it, and the right-click menu opens it, for SQL results too.
- The table structure works like a spreadsheet: the arrows move between cells, F2, Enter, a click or typing starts editing, Enter accepts and Esc restores the value.
- Queries with a replication password, a password in a connection string or a `SECRET` are no longer added to the history. The ones saved earlier stay until you clear it.

## 1.1.0 (2026-12-28)

**Български**

- SSL настройки за MySQL, MariaDB и PostgreSQL: собствен CA файл, връзка с име, което го няма в сертификата, и връзка без проверка на сертификата. „Тест на връзката“ казва дали връзката е шифрована и какво е проверено.
- При отказан сертификат програмата казва каква е причината.
- Базите и таблиците в списъците вдясно имат същото меню с десен бутон като в дървото.
- Програмата може да провери дали има нова версия и показва какво е новото. Проверката се изключва от настройките.
- Таблицата с данни се превърта плавно и при голям прозорец с много колони или с дълги текстове.

**English**

- SSL settings for MySQL, MariaDB and PostgreSQL: your own CA file, connecting with a name that is not in the certificate, and connecting without a certificate check. "Test connection" tells you whether the connection is encrypted and what was checked.
- When a certificate is refused, the program tells you why.
- Databases and tables in the lists on the right have the same right-click menu as in the tree.
- The program can check for a new version and shows what is new. The check can be turned off in the settings.
- The data table scrolls smoothly in a large window with many columns or with long texts.

## 1.0.0 (2026-12-27)

**Български**

Първа публична версия. Handy DB показва и променя данни в MySQL, MariaDB, PostgreSQL, SQL Server, Firebird, SQLite и файлове на Access.

- Таблици с филтри, подредба и попълване от клавиатурата; запис само след изрично разрешение за връзката.
- SQL заявки за четене и запис, история и експорт в CSV.
- Структура, изгледи, тригери, процедури, потребители и права, копие в `.sql` и копиране между връзки. Какво има за всяка база е в таблицата в README.
- Интерфейс на български и английски.

**English**

First public release. Handy DB browses and edits data in MySQL, MariaDB, PostgreSQL, SQL Server, Firebird, SQLite and Access files.

- Tables with filters, sorting and keyboard entry; writing only after you allow it for the connection.
- SQL queries that read and write, history and CSV export.
- Structure, views, triggers, procedures, users and privileges, copies to `.sql`, and copying between connections. The table in the README shows what each database has.
- Interface in English and Bulgarian.
