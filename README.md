# Handy DB

**English** · [Български](README.bg.md)

A desktop program for working with databases. Connections are in a tree on the left, and the data is in a grid on the right that you fill in and edit from the keyboard.
It works with MySQL, MariaDB, PostgreSQL, SQL Server, Firebird, SQLite and Access files, on Windows and Debian. It is free and open source.

![A table with data in Handy DB](docs/images/table-en.png)

## What it can do

| | MySQL, MariaDB | PostgreSQL | SQL Server | Firebird | SQLite | Access |
| --- | :---: | :---: | :---: | :---: | :---: | :---: |
| Browse, filter, sort | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ |
| SQL queries that read | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ ¹ |
| SQL statements that change data or structure | ✓ | ✓ | ✓ | ✓ | ✓ | – |
| Export to CSV | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ |
| Add, change and delete rows | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ ² |
| Structure: columns, indexes, keys | ✓ | ✓ | ✓ | ✓ | ✓ | view only |
| New database | ✓ | ✓ | ✓ | – | new file | – |
| Views and triggers | ✓ | ✓ | ✓ | ✓ | ✓ | – |
| Procedures and functions | ✓ | ✓ | ✓ | ✓ | – | – |
| Copy to `.sql` and restore | ✓ | ✓ | ✓ | ✓ | ✓ | – ³ |
| Drag to copy between connections | ✓ | ✓ | ✓ | ✓ | ✓ | to SQLite |
| Users and privileges | ✓ | ✓ | ✓ | ✓ | – | – |

¹ In the SQLite dialect, not the Access one.
² Only in tables with a primary key, with a few more [limits](docs/details.bg.md#access) (in Bulgarian).
³ The file can be saved as an SQLite database.

There is also a query history, SQL completion, a calendar for dates, light and dark themes, font size up to 150%, and an interface in English and Bulgarian.
You can add your own translation from the settings.

![An SQL query and its result](docs/images/sql-en.png)

## Installing

The files are in [Releases](https://github.com/NTsvetkov/HandyDB/releases).

**Windows x64.** Download `HandyDb.exe` and run it. There is no installer and .NET is not needed. The file is not signed, so Windows may show
a SmartScreen warning the first time. Choose **More info** and then **Run anyway**. On a managed computer this may be blocked, and it is up to
the administrator.

`HandyDb.exe` includes a Microsoft component for SQL Server (Microsoft.Data.SqlClient.SNI) that is not under the MIT license. By using `HandyDb.exe`
you also accept [its terms](THIRD-PARTY-NOTICES.txt). The Debian package does not contain it.

**Debian 12 and 13 (amd64, with a graphical desktop).** Download the `.deb` file and, in a terminal in its folder, run this with the exact file name:

```bash
sudo apt install ./handy-db_1.0.0_amd64.deb
```

The program is in the menu as **Handy DB**, or `handy-db` in a terminal. To remove it, run `sudo apt remove handy-db`.

## New versions

On start, at most once a day, Handy DB asks GitHub for the latest version. If there is a newer one, a small link under the tree shows what is new and opens the
download page. Nothing is downloaded or installed by itself. The request contains nothing about you, your databases or your connections, but GitHub sees your
IP address, as with any visit to a site. To turn it off, clear **Check for a new version** in the settings. **Check now** is there too.

What has changed in each version is in the [changelog](CHANGELOG.md).

## First steps

For a first try, open a copy of an SQLite file or one of the [Docker demos](docs/details.bg.md#локална-проба-с-mariadb) (described in Bulgarian).

1. Press **+** next to **Connections** and choose the kind of database.
2. Fill in the address, user and password, or pick the file for SQLite and Access. **Test connection** only checks access.
3. Press **Connect**. Double-click in the tree to open a database or a table.
4. To change data, turn on **Allow writing over this connection** in its settings (the pencil next to the name). Until then it is read-only.
   You also need privileges in the database itself.
5. For an SQL query, select a database and press **+ SQL**. **Ctrl+Enter** runs it. When writing is allowed, `INSERT`, `UPDATE`, `ALTER` and the
   rest run too, but the program first shows them and asks, and afterwards tells you how many rows were affected.

| Key | Action |
| --- | --- |
| **Insert**, or **↓** on the last row | New row |
| **Enter** | Next field; on the last one, saves the row |
| **Ctrl+S** | Save in the active tab |
| **Delete** | `NULL` in the selected cells; deletes whole selected rows after confirmation |
| **Esc** | Discard unsaved changes |
| **F5** | Refresh; in an SQL tab, run |
| **Ctrl+T**, **Ctrl+F**, **Ctrl+W** | New SQL tab, search, close the tab |

## Before you write to a real database

- **Make a copy.** A structure change or a deleted table cannot be undone with a button. Right-click the database to make a copy.
- **Read the statement.** For changes to structure, privileges and code, the program shows it first and waits for confirmation. For rows, turn on
  **Show the SQL statement before saving** in the settings.
- **A statement in the SQL tab can affect everything.** `UPDATE` or `DELETE` without `WHERE` gets a separate question, but not inside the code of a procedure or
  in text passed to `EXECUTE`. If something fails halfway, the changes are
  rolled back, but some commands are saved at once together with everything before them: in MySQL, MariaDB and Firebird these are `CREATE`, `ALTER` and
  `DROP`. The program says which ones before running, and what has stayed afterwards. If the connection
  is lost, that cannot be known, and the program tells you which statements to check.
- **Restoring from a `.sql` file cannot always be undone.** With PostgreSQL, SQL Server and SQLite it is a single transaction, but if the
  connection drops right at the end, check the database. With MySQL, MariaDB and Firebird, whatever ran before an error may remain, so restore into a new or
  empty database first. Also read the warnings at the end: they list any skipped objects.
- **MyISAM and Aria** in MySQL and MariaDB cannot undo what was written. After an error, some of the rows may already be saved.
- **The history is plain text.** Statements with `PASSWORD '…'` or `IDENTIFIED BY '…'` are not added to it, even when they are refused, but a password written in
  any other way stays on this computer. You can clear the history or turn it
  off in the settings, but the old code of changed and deleted procedures, views and triggers is still kept.
- **Access with a password.** A file over 400 MB is read through a temporary copy on disk that is not encrypted. It is deleted on closing.

If you choose **Remember the password**, it is kept in Windows Credential Manager, or in the system keyring on Linux. Other settings are in
`%LOCALAPPDATA%\HandyDb` or `~/.local/share/HandyDb`.

## What it cannot do

- The SQL tab does not take `BEGIN`, `COMMIT` and `ROLLBACK`: the program starts and commits the transaction itself. For Access the tab only reads.
- It does not copy between different kinds of databases, except from Access to SQLite.
- There are no SSH tunnels, CSV import, structure comparison or diagrams.
- Binary values are shown only as a size and cannot be edited.
- Views and tables without a primary key are read-only. In PostgreSQL, SQL Server and Firebird a suitable unique key is enough, and in SQLite an
  ordinary table can be edited without a key too, unless its hidden row number (`rowid`) is not reachable.
- MySQL, MariaDB and PostgreSQL on another computer need an encrypted connection (SSL/TLS). The server certificate is checked, and you can choose
  your own CA file. For them and for SQL Server the check can be turned off, and for an old Firebird an unencrypted connection can be allowed.
- There is no sign-in with a client certificate.
- InterBase is not supported. There are no packages for macOS or ARM.

## What has been tested

This is a first version. The automated tests run against MariaDB 11.4, MySQL 8.4, PostgreSQL 18, SQL Server 2022, Firebird 5.0 and 2.5, and SQLite and Access files.

**Not tested yet:**

- other server versions, apart from copying to `.sql` from PostgreSQL 13;
- SQL Server with a Windows sign-in, with an instance name (`localhost\SQLEXPRESS`), or on another computer with a real certificate;
- Access 97 files, and `.accdb` or password-protected files on Linux;
- Linux with Wayland, a full GNOME or KDE desktop, or KWallet. The package has been checked mostly in Debian containers.

If something does not work, [report it here](https://github.com/NTsvetkov/HandyDB/issues) with the program version (in the settings) and the kind and version of the database, but without passwords or real data.

## More

- [Detailed description](docs/details.bg.md), in Bulgarian: each database separately, the known limits, the Docker demo databases and the tests.
- To build it with the .NET 10 SDK: `dotnet run --project src`. The packages are made with `dotnet publish src -p:PublishProfile=win-x64` and `pwsh packaging/linux/build-deb.ps1` (with Docker).
- License: [MIT](LICENSE). The libraries inside it have [their own licenses](THIRD-PARTY-NOTICES.txt). They are also in the program settings, next to the version number.
- Idea, testing and decisions: Nikolai Tsvetkov. The program was started with Codex. The improved design, the support for the other kinds of databases
  and the later features were made with Claude. The independent audit is by Codex.
- Icon by <a href='https://www.iconpacks.net/?utm_source=link-attribution&utm_content=16981'>Iconpacks</a>
