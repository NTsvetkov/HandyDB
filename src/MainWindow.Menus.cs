using Avalonia.Controls;
using Avalonia.Input;

namespace HandyDb;

/// <summary>Менютата с десен бутон за базите, схемите, таблиците и останалото в тях.</summary>
internal sealed partial class MainWindow
{
    /// <summary>Действията за един ред. Дървото и списъците вдясно ги вземат оттук, за да са еднакви.</summary>
    private List<Control> ObjectMenu(NavigationNode node)
    {
        List<Control> items = [];
        if (SchemaOf(node) is { } target)
        {
            var query = new MenuItem { Header = Tr("Нов SQL таб") };
            query.Click += (_, _) => OpenQuery(target);
            items.Add(query);
            if (node.SqlSchema is { } schema)
            {
                var list = new MenuItem { Header = Tr("Списък с таблиците") };
                list.Click += (_, _) => OpenList(schema);
                items.Insert(0, list);
            }
            if (node.SqlSchema is { } place)
            {
                var table = new MenuItem { Header = Tr("Нова таблица…") };
                Ui.RequireWrites(table, place.Browser);
                table.Click += (_, _) => CreateTable(place);
                items.Add(table);
                foreach (var kind in place.Browser.RoutineKinds)
                    items.Add(NewItem(place, kind));
                items.Add(InfoItem(place.Browser is PostgresBrowser or SqlServerBrowser ? Tr("Информация за схемата") : Tr("Информация за базата"),
                    () => new InfoWindow(InfoTarget.Of(place))));
            }
            if (node.SqlSchema is { Browser: MySqlBrowser owner } database)
            {
                var collation = new MenuItem { Header = Tr("Кодировка на базата…"), IsEnabled = owner.AllowWrites };
                ToolTip.SetTip(collation, owner.AllowWrites ? null
                    : owner.NoWrites);
                ToolTip.SetShowOnDisabled(collation, true);
                collation.Click += async (_, _) => await ChangeDatabaseAsync(database);
                items.Add(collation);
                items.Add(DuplicateItem(Tr("Дублирай базата…"), owner, database.Name));
                items.Add(new Separator());
                items.Add(BackupItem(Tr("Копие на базата в .sql…"), owner, database.Name, null));
                items.Add(RestoreItem(owner, database.Name));
                items.Add(new Separator());
                items.Add(AccessItem(owner, database.Name, null));
                items.Add(new Separator());
                items.Add(DropItem(Tr("Изтрий базата…"), owner, database.Name, null));
            }
            else if (node.SqlSchema is { Browser: SqliteBrowser file })
            {
                var duplicate = new MenuItem { Header = file is AccessBrowser ? Tr("Запази като SQLite…") : Tr("Дублирай в нов файл…") };
                duplicate.Click += async (_, _) => await DuplicateFileAsync(file);
                items.Add(duplicate);
                items.Add(new Separator());
                items.Add(BackupItem(Tr("Копие на базата в .sql…"), file, SqliteBrowser.Main, null));
                items.Add(RestoreItem(file, SqliteBrowser.Main));
            }
            else if (node.SqlSchema is { Browser: FirebirdBrowser firebird } only)
            {
                var duplicate = new MenuItem { Header = Tr("Дублирай в нов файл…") };
                Ui.RequireWrites(duplicate, firebird);
                duplicate.Click += (_, _) => ShowTransfer(new DuplicateWindow(firebird, only.Name));
                items.Add(duplicate);
                items.Add(new Separator());
                items.Add(BackupItem(Tr("Копие на базата в .sql…"), firebird, only.Name, null));
                items.Add(RestoreItem(firebird, only.Name));
            }
            else if (node.SqlSchema is { } inside)
            {
                items.Add(DuplicateItem(Tr("Дублирай схемата…"), inside.Browser, inside.Name));
                items.Add(new Separator());
                items.Add(BackupItem(Tr("Копие на схемата в .sql…"), inside.Browser, inside.Name, null));
                items.Add(new Separator());
                items.Add(AccessItem(inside.Browser, inside.Name, null));
                items.Add(new Separator());
                items.Add(DropItem(Tr("Изтрий схемата…"), inside.Browser, inside.Name, null));
            }
            if (node.LiveTable is { } opened)
            {
                var open = new MenuItem { Header = Tr("Отвори") };
                open.Click += (_, _) => OpenLive(opened);
                items.Insert(0, open);
            }
            if (node.Routine is { } routine)
            {
                var code = new MenuItem { Header = Tr("Код на ") + routine.Kind switch
                    { RoutineKind.View => Tr("изгледа"), RoutineKind.Trigger => Tr("тригера"), RoutineKind.Procedure => Tr("процедурата"), _ => Tr("функцията") } };
                code.Click += (_, _) => OpenRoutine(routine);
                items.Insert(node.LiveTable is null ? 0 : 1, code);
                if (routine.Kind is RoutineKind.Procedure or RoutineKind.Function)
                {
                    var call = new MenuItem { Header = Tr("Пусни…") };
                    call.Click += (_, _) => ShowTransfer(new CallWindow(routine));
                    Ui.RequireWrites(call, routine.Browser);
                    items.Insert(1, call);
                }
                if (routine.Kind != RoutineKind.View)
                {
                    var drop = new MenuItem { Header = Tr("Изтрий…"), InputGesture = new KeyGesture(Key.Delete) };
                    drop.Click += async (_, _) => await DropRoutineAsync(routine);
                    Ui.RequireWrites(drop, routine.Browser);
                    items.Add(new Separator());
                    items.Add(drop);
                }
            }
            if (node.Group is { } group)
                items.Insert(0, NewItem(group.Schema, group.Kind));
            if (node.LiveTable is { } any && node.Routine is null)
            {
                var structure = new MenuItem { Header = Tr("Структура на таблицата") };
                structure.Click += (_, _) => OpenStructure(any);
                items.Add(structure);
            }
            if (node.LiveTable is { } described)
                items.Add(InfoItem(node.Routine is null ? Tr("Информация за таблицата") : Tr("Информация за изгледа"), () => new InfoWindow(InfoTarget.Of(described, node.Routine is not null))));
            if (node.LiveTable is { Browser: MySqlBrowser } live && node.Routine is null)
            {
                var engine = new MenuItem { Header = Tr("Смени типа (MyISAM / InnoDB)…"), IsEnabled = live.Browser.AllowWrites };
                ToolTip.SetTip(engine, live.Browser.AllowWrites ? null
                    : live.Browser.NoWrites);
                ToolTip.SetShowOnDisabled(engine, true);
                engine.Click += async (_, _) => await ChangeEngineAsync(live);
                items.Add(engine);
            }
            if (node.LiveTable is { } last)
            {
                if (last.Browser.HasUsers)
                    items.Add(AccessItem(last.Browser, last.Schema, last.Name));
                items.Add(new Separator());
                items.Add(BackupItem(Tr("Копие на таблицата в .sql…"), last.Browser, last.Schema, [last.Name]));
                items.Add(new Separator());
                items.Add(DropItem(Tr("Изтрий…"), last.Browser, last.Schema, [last.Name]));
            }
        }
        if (node.Database is { } server)
        {
            var query = new MenuItem { Header = Tr("Нов SQL таб") };
            query.Click += (_, _) => OpenQuery(new SqlSchema(server, server.QuerySchema("public")));
            items.Add(query);
            items.Add(InfoItem(Tr("Информация за базата"), () => new InfoWindow(new InfoTarget(node.Label, server.Connection.Name, Ui.Icons.Database, server))));
        }
        if (node.Database is SqlServerBrowser sqlServer)
            foreach (var item in new Control[] {
                SchemaItem(sqlServer, node), DuplicateItem(Tr("Дублирай базата…"), sqlServer.Connection, node.Label), new Separator(),
                BackupItem(Tr("Копие на базата в .sql…"), sqlServer.Connection, node.Label, null), RestoreItem(sqlServer.Connection, node.Label), new Separator(),
                AccessItem(sqlServer.Connection, node.Label, null), new Separator(),
                DropItem(Tr("Изтрий базата…"), sqlServer.Connection, node.Label, null)
            })
                items.Add(item);
        if (node.Database is PostgresBrowser postgres)
        {
            var schema = SchemaItem(postgres, node);
            foreach (var item in new Control[]
                {
                    schema, DuplicateItem(Tr("Дублирай базата…"), postgres.Connection, node.Label), new Separator(), BackupItem(Tr("Копие на базата в .sql…"), postgres.Connection, node.Label, null), RestoreItem(postgres.Connection, node.Label),
                    new Separator(), AccessItem(postgres.Connection, node.Label, null), new Separator(), DropItem(Tr("Изтрий базата…"), postgres.Connection, node.Label, null)
                })
                items.Add(item);
        }
        return items;
    }

    /// <summary>Менюто за избраното в списъка с таблици. При няколко остава само това, което важи за всички.</summary>
    private List<Control> TablesMenu(SqlSchema schema, SqlTable[] tables)
    {
        if (tables is [])
            return [];
        if (tables is [var table])
            return ObjectMenu(PathTo(node => node.LiveTable == table).LastOrDefault() ?? new NavigationNode(table.Name, LiveTable: table));
        var names = tables.Select(item => item.Name).ToArray();
        return [BackupItem(Tr("Копие на избраните в .sql…"), schema.Browser, schema.Name, names), new Separator(),
            DropItem(Tr("Изтрий избраните…"), schema.Browser, schema.Name, names)];
    }

    private MenuItem InfoItem(string header, Func<InfoWindow> window)
    {
        var item = new MenuItem { Header = header };
        // Не е модален, за да може да се сравнят две таблици или бази.
        item.Click += (_, _) => window().Show(this);
        return item;
    }

    private MenuItem NewItem(SqlSchema place, RoutineKind kind)
    {
        var item = new MenuItem { Header = kind switch
            { RoutineKind.View => Tr("Нов изглед…"), RoutineKind.Trigger => Tr("Нов тригер…"), RoutineKind.Procedure => Tr("Нова процедура…"), _ => Tr("Нова функция…") } };
        Ui.RequireWrites(item, place.Browser);
        item.Click += (_, _) => CreateRoutine(place, kind);
        return item;
    }

    private MenuItem SchemaItem(SqlBrowser browser, NavigationNode database)
    {
        var item = new MenuItem { Header = Tr("Нова схема…") };
        Ui.RequireWrites(item, browser);
        item.Click += async (_, _) => await CreateSchemaAsync(browser, database);
        return item;
    }

    private MenuItem BackupItem(string header, SqlBrowser browser, string schema, string[]? names)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => ShowTransfer(new BackupWindow(browser, schema, names));
        return item;
    }

    private MenuItem DuplicateItem(string header, SqlBrowser browser, string schema)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => ShowTransfer(new CopyWindow(new DraggedTables(browser, schema, null), browser, browser.FreeName(schema), ChangeTablesAsync));
        Ui.RequireWrites(item, browser);
        return item;
    }

    private MenuItem AccessItem(SqlBrowser browser, string schema, string? table)
    {
        var item = new MenuItem { Header = Tr("Кой има достъп…") };
        item.Click += (_, _) => ShowAccess(browser, schema, table);
        return item;
    }

    private MenuItem DropItem(string header, SqlBrowser browser, string schema, string[]? names)
    {
        var item = new MenuItem { Header = header, InputGesture = new KeyGesture(Key.Delete) };
        item.Click += (_, _) => Drop(browser, schema, names);
        Ui.RequireWrites(item, browser);
        return item;
    }

    private MenuItem RestoreItem(SqlBrowser browser, string schema)
    {
        var item = new MenuItem { Header = Tr("Върни от .sql файл…"), IsEnabled = browser.AllowWrites };
        ToolTip.SetTip(item, browser.AllowWrites ? null
            : browser.NoWrites);
        ToolTip.SetShowOnDisabled(item, true);
        item.Click += async (_, _) => await RestoreAsync(browser, schema);
        return item;
    }
}
