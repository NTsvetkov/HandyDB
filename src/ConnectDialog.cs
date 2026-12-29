using System.ComponentModel;
using System.Data.Common;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace HandyDb;

internal sealed class ConnectionResult(ConnectionProfile profile, SqlBrowser? browser,
    NavigationNode[] databases, bool rememberProfile, string? passwordToSave, bool forgetPassword)
{
    public ConnectionProfile Profile { get; } = profile;
    public SqlBrowser? Browser { get; } = browser;
    public NavigationNode[] Databases { get; } = databases;
    public bool RememberProfile { get; } = rememberProfile;
    public string? PasswordToSave { get; } = passwordToSave;
    public bool ForgetPassword { get; } = forgetPassword;
}

internal sealed class ConnectDialog : Window
{
    public ConnectDialog(ConnectionProfile? existing = null, bool saved = false, bool editing = false,
        string? problem = null, IEnumerable<string>? takenNames = null, string? storedPassword = null)
    {
        Title = editing ? Tr("Редактиране на връзка") : existing is null ? Tr("Нова връзка") : Tr("Свързване");
        Width = 530;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var inputs = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("110,*,Auto,72")
        };
        var kind = new ComboBox
        {
            ItemsSource = new[] { "MySQL / MariaDB", "PostgreSQL", Tr("SQLite (файл)"), "SQL Server", "Firebird", Tr("Access (файл)") }, SelectedIndex = (int)(existing?.Kind ?? DatabaseKind.MySql),
            // Друг вид база е друга връзка, със собствена парола.
            IsEnabled = existing is null, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        Avalonia.Automation.AutomationProperties.SetName(kind, Tr("Вид"));
        Place(Ui.Text(Tr("Вид")).Use(TextBlock.ForegroundProperty, Ui.Muted), 0, 0, 1);
        Place(kind, 0, 1, 3);
        bool IsMySql() => kind.SelectedIndex == (int)DatabaseKind.MySql;
        bool IsPostgres() => kind.SelectedIndex == (int)DatabaseKind.PostgreSql;
        bool IsSqlite() => kind.SelectedIndex == (int)DatabaseKind.Sqlite;
        bool IsAccess() => kind.SelectedIndex == (int)DatabaseKind.Access;
        bool IsFile() => IsSqlite() || IsAccess();
        bool IsSqlServer() => kind.SelectedIndex == (int)DatabaseKind.SqlServer;
        bool IsFirebird() => kind.SelectedIndex == (int)DatabaseKind.Firebird;
        var name = Field(Tr("Име"), existing?.Name ?? "", 1);
        // При SQLite и Access на мястото на хоста стои файлът.
        var file = new TextBox { Text = existing?.Kind is DatabaseKind.Sqlite or DatabaseKind.Access ? existing.Database : "" };
        Avalonia.Automation.AutomationProperties.SetName(file, Tr("Файл"));
        var openFile = Ui.Button(Tr("Отвори…"));
        var newFile = Ui.Button(Tr("Нов…"), tip: Tr("Създава нов празен файл"));
        var pick = Ui.Row(openFile, newFile);
        pick.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(pick, Dock.Right);
        Place(Ui.Text(Tr("Файл")).Use(TextBlock.ForegroundProperty, Ui.Muted), 2, 0, 1);
        Place(new DockPanel { Children = { pick, file } }, 2, 1, 3);
        Control[] fileControls = [.. inputs.Children.Where(control => Grid.GetRow(control) == 2)];
        var host = Field(Tr("Хост"), existing?.Kind is DatabaseKind.Sqlite or DatabaseKind.Access ? "" : existing?.Host ?? "127.0.0.1", 2, span: 1);
        var port = Field(Tr("Порт"), existing?.Port.ToString() ?? "3306", 2, column: 2, span: 1);
        var user = Field(Tr("Потребител"), existing?.User ?? "", 3);
        var password = Field(Tr("Парола"), "", 4);
        password.PasswordChar = '●';
        var database = Field(Tr("База"), existing?.Kind is DatabaseKind.PostgreSql or DatabaseKind.SqlServer or DatabaseKind.Firebird ? existing.Database : "", 5);

        var remember = new CheckBox { Content = Tr("Запази профила"), IsChecked = true, IsVisible = !saved };
        Place(remember, 6, 1, 3);
        var rememberPassword = new CheckBox
        {
            Content = Tr("Запомни паролата"),
        };
        Place(rememberPassword, 7, 1, 3);
        var allowWrites = new CheckBox
        {
            Content = Tr("Разреши запис в тази връзка"), IsChecked = existing?.AllowWrites == true,
            IsEnabled = existing is null || editing
        };
        Place(allowWrites, 8, 1, 3);
        var trust = new CheckBox { Content = Tr("Приеми сертификата без проверка"), IsChecked = existing?.TrustCertificate == true, IsEnabled = existing is null || editing };
        ToolTip.SetTip(trust, Tr("Връзката пак е криптирана, но не се проверява дали отсреща е точно този сървър. Нужно е при повечето сървъри в местна мрежа. " +
            "За сървър на този компютър няма значение."));
        Place(trust, 9, 1, 3);
        var anyName = new CheckBox { Content = Tr("Не проверявай името в сертификата"), IsChecked = existing?.AnyCertificateName == true };
        ToolTip.SetTip(anyName, Tr("Издателят на сертификата пак се проверява. Нужно е, когато се свързваш по адрес или с име, което го няма в сертификата."));
        Place(anyName, 12, 1, 3);
        var ca = new TextBox { Text = existing?.CaFile ?? "", PlaceholderText = Tr("по избор") };
        Avalonia.Automation.AutomationProperties.SetName(ca, Tr("SSL CA файл"));
        ToolTip.SetTip(ca, Tr("Файлът (PEM) с издателя на сертификата на сървъра. Нужен е, когато сертификатът е от собствен издател или сървърът сам си го е издал. " +
            "Тогава се проверява и сървър на този компютър, например през тунел."));
        var openCa = Ui.Button(Tr("Отвори…"));
        openCa.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(openCa, Dock.Right);
        Place(Ui.Text(Tr("SSL CA файл")).Use(TextBlock.ForegroundProperty, Ui.Muted), 13, 0, 1);
        Place(new DockPanel { Children = { openCa, ca } }, 13, 1, 3);
        var withoutSsl = new CheckBox { Content = Tr("Връзка без SSL"), IsChecked = existing?.WithoutSsl == true, IsEnabled = existing is null || editing };
        ToolTip.SetTip(withoutSsl, Tr("Нужно е за сървър на друг компютър, който няма SSL. Тогава паролата и данните минават по мрежата открито, затова е само за позната мрежа."));
        Place(withoutSsl, 14, 1, 3);
        void ShowTrust()
        {
            // В SQL Server отметката за SSL я няма и не бива да заключва другата.
            trust.IsEnabled = (existing is null || editing) && (withoutSsl.IsChecked != true || IsSqlServer());
            anyName.IsEnabled = ca.IsEnabled = openCa.IsEnabled = trust.IsEnabled && trust.IsChecked != true;
        }
        withoutSsl.IsCheckedChanged += (_, _) => ShowTrust();
        trust.IsCheckedChanged += (_, _) => ShowTrust();
        ShowTrust();
        var unencrypted = new CheckBox { Content = Tr("Позволи връзка без шифроване"), IsChecked = existing?.AllowUnencrypted == true, IsEnabled = existing is null || editing };
        ToolTip.SetTip(unencrypted, Tr("Нужно е за сървър на друг компютър, който не може да шифрова, например Firebird 2.5. Тогава данните минават по мрежата открито. " +
            "За сървър на този компютър няма значение."));
        Place(unencrypted, 11, 1, 3);
        string[] charsets = ["", "UTF8", "WIN1251"];
        var charset = new ComboBox
        {
            ItemsSource = new[] { Tr("според базата"), "UTF-8", Tr("Windows-1251 (кирилица)") }, SelectedIndex = Math.Max(0, Array.IndexOf(charsets, existing?.Charset ?? "")),
            IsEnabled = existing is null || editing, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        Avalonia.Automation.AutomationProperties.SetName(charset, Tr("Кодировка"));
        ToolTip.SetTip(charset, Tr("Смени я само ако кирилицата се вижда грешно. По-старите бази често са без посочена кодировка и тогава Handy DB приема, че е Windows-1251."));
        Place(Ui.Text(Tr("Кодировка")).Use(TextBlock.ForegroundProperty, Ui.Muted), 10, 0, 1);
        Place(charset, 10, 1, 3);
        void ShowKind()
        {
            foreach (var control in inputs.Children)
                control.IsVisible = Grid.GetRow(control) switch
                {
                    2 => fileControls.Contains(control) == IsFile(),
                    3 => !IsFile(),
                    4 => !IsSqlite(),
                    5 => IsPostgres() || IsSqlServer() || IsFirebird(),
                    6 => !saved,
                    7 => !IsSqlite(),
                    9 => IsSqlServer() || IsMySql() || IsPostgres(),
                    10 or 11 => IsFirebird(),
                    12 or 13 or 14 => IsMySql() || IsPostgres(),
                    _ => true
                };
            ShowTrust();
            newFile.IsVisible = IsSqlite();
            password.PlaceholderText = IsAccess() ? Tr("само ако файлът има парола") : "";
            allowWrites.Content = IsAccess() ? Tr("Разреши промяна на редове в този файл") : Tr("Разреши запис в тази връзка");
            ToolTip.SetTip(file, IsAccess() ? Tr("Данните се четат във временно копие. SQL заявките са на езика на SQLite, а запазените заявки в Access не се виждат.")
                : Tr("Handy DB отваря файла само докато чете или пише в него, затова и друга програма може да го ползва."));
            database.PlaceholderText = IsSqlServer() ? Tr("по избор") : IsFirebird() ? Tr("път на сървъра, например D:\\data\\firma.fdb") : "postgres";
            ToolTip.SetTip(database, IsSqlServer() ? Tr("Нужна е само ако потребителят може да влиза в една определена база.")
                : IsFirebird() ? Tr("Целият път до файла, както е на компютъра със сървъра, или кратко име от databases.conf (aliases.conf при 2.5).")
                : Tr("PostgreSQL иска база още при влизането. После в дървото се виждат всички, до които имаш достъп."));
            user.PlaceholderText = !IsSqlServer() ? "" : OperatingSystem.IsWindows() ? Tr("празно: влиза с профила ти в Windows") : Tr("празно: влиза с билет от Kerberos");
            ToolTip.SetTip(host, IsSqlServer() ? Tr("Може да е с име на инстанция, например localhost\\SQLEXPRESS. Тогава остави порта 1433.") : null);
        }
        kind.SelectionChanged += (_, _) =>
        {
            // Портът се сменя само ако е останал обичайният за другия вид.
            if (port.Text is "3306" or "5432" or "1433" or "3050")
                port.Text = IsPostgres() ? "5432" : IsSqlServer() ? "1433" : IsFirebird() ? "3050" : "3306";
            ShowKind();
        };
        remember.IsCheckedChanged += (_, _) =>
        {
            rememberPassword.IsEnabled = remember.IsChecked == true;
            if (!rememberPassword.IsEnabled)
                rememberPassword.IsChecked = false;
        };

        var message = new TextBlock { TextWrapping = TextWrapping.Wrap, MinHeight = 20 };
        message.Text = problem;
        var hadSavedPassword = storedPassword is not null;
        if (hadSavedPassword)
        {
            password.Text = storedPassword;
            rememberPassword.IsChecked = true;
        }
        var connect = Ui.Button(editing ? Tr("Запази") : Tr("Свържи"), primary: true);
        connect.IsDefault = true;
        var test = Ui.Button(Tr("Тест на връзката"));
        var demo = DemoLink(Tr("само за четене"));
        var editDemo = DemoLink(Tr("за редактиране"));
        editDemo.IsVisible = existing is null;
        var postgresDemo = DemoLink("PostgreSQL");
        postgresDemo.IsVisible = existing is null;
        var serverDemo = DemoLink("SQL Server");
        serverDemo.IsVisible = existing is null;
        var firebirdDemo = DemoLink("Firebird");
        firebirdDemo.IsVisible = existing is null;
        var cancel = Ui.Button(Tr("Отказ"));
        cancel.IsCancel = true;
        // Шрифтът под Linux е по-широк и връзките може да не се поберат на един ред.
        var demos = new WrapPanel { ItemSpacing = 6, LineSpacing = 2, Children = { Ui.MutedText(Tr("Попълни с Docker демо:")), demo, editDemo, postgresDemo, serverDemo, firebirdDemo } };
        var actions = new DockPanel { Margin = new Thickness(18, 12) };
        var confirm = Ui.Row(cancel, connect);
        DockPanel.SetDock(confirm, Dock.Right);
        actions.Children.Add(confirm);
        test.HorizontalAlignment = HorizontalAlignment.Left;
        actions.Children.Add(test);
        Content = new StackPanel
        {
            Children =
            {
                new StackPanel { Margin = new Thickness(18, 18, 18, 10), Spacing = 8, Children = { inputs, message, demos } },
                new Border { Child = actions, BorderThickness = new Thickness(0, 1, 0, 0) }.Use(Border.BorderBrushProperty, Ui.Line)
            }
        };
        cancel.Click += (_, _) => Close();
        string? created = null;
        void Use(string? path)
        {
            if (path is null)
                return;
            file.Text = path;
            if (string.IsNullOrWhiteSpace(name.Text))
                name.Text = Path.GetFileNameWithoutExtension(path);
        }
        openFile.Click += async (_, _) =>
        {
            var chosen = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = IsAccess() ? Tr("База на Access") : Tr("База на SQLite"),
                FileTypeFilter = [IsAccess() ? new FilePickerFileType("Access") { Patterns = ["*.mdb", "*.accdb", "*.MDB", "*.ACCDB"] }
                    : new FilePickerFileType("SQLite") { Patterns = ["*.db", "*.db3", "*.sqlite", "*.sqlite3", "*.s3db"] },
                    new FilePickerFileType(Tr("Всички файлове")) { Patterns = ["*"] }]
            });
            Use(chosen.Count == 0 ? null : chosen[0].TryGetLocalPath());
        };
        openCa.Click += async (_, _) =>
        {
            var chosen = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Tr("SSL CA файл"),
                FileTypeFilter = [new FilePickerFileType("PEM") { Patterns = ["*.pem", "*.crt", "*.cer", "*.PEM", "*.CRT", "*.CER"] },
                    new FilePickerFileType(Tr("Всички файлове")) { Patterns = ["*"] }]
            });
            if (chosen.Count > 0 && chosen[0].TryGetLocalPath() is { } path)
                ca.Text = path;
        };
        newFile.Click += async (_, _) =>
        {
            // Избран наличен файл само се отваря и нищо в него не се презаписва.
            var chosen = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Tr("Нова база на SQLite"), SuggestedFileName = Tr("база.db"), DefaultExtension = "db", ShowOverwritePrompt = false,
                FileTypeChoices = [new FilePickerFileType("SQLite") { Patterns = ["*.db"] }]
            });
            Use(created = chosen?.TryGetLocalPath());
            if (created is not null)
                allowWrites.IsChecked = true;
        };
        postgresDemo.Click += (_, _) =>
        {
            kind.SelectedIndex = (int)DatabaseKind.PostgreSql;
            name.Text = Tr("Локален PostgreSQL");
            host.Text = "127.0.0.1";
            port.Text = "33320";
            user.Text = "handy_editor";
            password.Text = "handy-edit-demo";
            database.Text = "handy_demo";
            allowWrites.IsChecked = true;
        };
        serverDemo.Click += (_, _) =>
        {
            kind.SelectedIndex = (int)DatabaseKind.SqlServer;
            name.Text = Tr("Локален SQL Server");
            host.Text = "127.0.0.1";
            port.Text = "33322";
            user.Text = "handy_editor";
            password.Text = "handy-edit-demo";
            database.Text = "";
            allowWrites.IsChecked = true;
        };
        firebirdDemo.Click += (_, _) =>
        {
            kind.SelectedIndex = (int)DatabaseKind.Firebird;
            name.Text = Tr("Локален Firebird");
            host.Text = "127.0.0.1";
            port.Text = "33324";
            user.Text = "handy_editor";
            password.Text = "handy-edit-demo";
            database.Text = "/var/lib/firebird/data/handy_demo.fdb";
            allowWrites.IsChecked = true;
            charset.SelectedIndex = 0;
        };
        demo.Click += (_, _) =>
        {
            kind.SelectedIndex = existing is null ? (int)DatabaseKind.MySql : kind.SelectedIndex;
            name.Text = existing?.Name ?? Tr("Локален MariaDB");
            host.Text = "127.0.0.1";
            port.Text = "33316";
            user.Text = "handy_reader";
            password.Text = "handy-demo-readonly";
            allowWrites.IsChecked = false;
        };
        editDemo.Click += (_, _) =>
        {
            kind.SelectedIndex = (int)DatabaseKind.MySql;
            name.Text = Tr("Локална MariaDB · редактиране");
            host.Text = "127.0.0.1";
            port.Text = "33317";
            user.Text = "handy_editor";
            password.Text = "handy-edit-demo";
            allowWrites.IsChecked = true;
        };
        if (existing is not null)
        {
            name.IsReadOnly = file.IsReadOnly = host.IsReadOnly = port.IsReadOnly = user.IsReadOnly = database.IsReadOnly = !editing;
            demo.IsVisible = existing.Host == "127.0.0.1" && existing.Port == 33316 && existing.User == "handy_reader";
            demos.IsVisible = demo.IsVisible;
            pick.IsEnabled = editing;
        }
        if (editing)
        {
            // A stored password belongs to the original endpoint and user.
            password.Text = "";
            password.PlaceholderText = hadSavedPassword ? Tr("Празно поле запазва текущата парола") : "";
        }

        kind.SelectionChanged += (_, _) => demos.IsVisible = existing is null && !IsFile();
        ShowKind();
        if (problem is not null)
            Opened += (_, _) => password.Focus();
        connect.Click += async (_, _) => await TryConnection(false);
        test.Click += async (_, _) => await TryConnection(true);

        async Task TryConnection(bool testing)
        {
            var path = (file.Text ?? "").Trim().Trim('"');
            uint portNumber = 0;
            if (IsFile())
            {
                if (path.Length == 0 || !Path.IsPathFullyQualified(path))
                {
                    message.Text = Tr("Избери файл или напиши целия път до него.");
                    return;
                }
            }
            else if (!uint.TryParse(port.Text, out portNumber) || portNumber is 0 or > 65535 ||
                string.IsNullOrWhiteSpace(host.Text) || host.Text.Contains(',') || string.IsNullOrWhiteSpace(user.Text) && !IsSqlServer())
            {
                message.Text = Tr("Въведи един хост, валиден порт и потребител.");
                return;
            }
            else if (IsFirebird() && string.IsNullOrWhiteSpace(database.Text))
            {
                message.Text = Tr("Въведи базата: целия път до файла на сървъра или името му от databases.conf.");
                return;
            }

            var title = string.IsNullOrWhiteSpace(name.Text) ? IsFile() ? Path.GetFileNameWithoutExtension(path) : host.Text!.Trim() : name.Text.Trim();
            // Непромененото име остава, дори когато и друга връзка вече е със същото.
            if (title != existing?.Name)
                title = ProfileStore.UniqueName(title, takenNames ?? []);
            var profile = new ConnectionProfile(existing?.Id ?? Guid.NewGuid(), title,
                IsFile() ? "" : host.Text!.Trim(), portNumber, IsFile() ? "" : user.Text?.Trim() ?? "",
                allowWrites.IsChecked == true, (DatabaseKind)kind.SelectedIndex,
                IsFile() ? path : IsPostgres() || IsSqlServer() || IsFirebird() ? database.Text?.Trim() ?? "" : "", (IsSqlServer() || IsMySql() || IsPostgres()) && trust.IsChecked == true,
                IsFirebird() ? charsets[Math.Max(0, charset.SelectedIndex)] : "", IsFirebird() && unencrypted.IsChecked == true,
                (IsMySql() || IsPostgres()) && anyName.IsChecked == true, IsMySql() || IsPostgres() ? (ca.Text ?? "").Trim().Trim('"') : "",
                (IsMySql() || IsPostgres()) && withoutSsl.IsChecked == true);
            var sameEndpoint = existing is not null &&
                string.Equals(profile.Host, existing.Host, StringComparison.OrdinalIgnoreCase) &&
                profile.Port == existing.Port && profile.User == existing.User && (!IsAccess() || profile.Database == existing.Database);
            var typedPassword = password.Text ?? "";
            var reusePassword = editing && hadSavedPassword && sameEndpoint &&
                rememberPassword.IsChecked == true && typedPassword.Length == 0;
            if (editing && !testing)
            {
                var storePassword = rememberPassword.IsChecked == true && typedPassword.Length > 0;
                if (rememberPassword.IsChecked == true && !reusePassword && !storePassword)
                {
                    message.Text = Tr("Въведи парола за този хост и потребител или махни отметката.");
                    return;
                }
                Close(new ConnectionResult(profile, null, [], true, storePassword ? typedPassword : null,
                    !reusePassword && !storePassword));
                return;
            }

            inputs.IsEnabled = connect.IsEnabled = test.IsEnabled = demos.IsEnabled = false;
            message.Text = testing ? Tr("Проверка…") : Tr("Свързване…");
            SqlBrowser? browser = null;
            try
            {
                var loginPassword = reusePassword ? await PasswordStore.ReadAsync(profile.Id) ?? "" : typedPassword;
                if (IsSqlite() && path == created && !File.Exists(path))
                    File.Create(path).Dispose();
                browser = SqlBrowser.Create(profile, loginPassword);
                if (testing)
                {
                    await browser.TestAsync();
                    message.Text = ServerCertificate.Tested(profile);
                    return;
                }

                var node = await browser.DiscoverAsync();
                if (IsVisible)
                {
                    var persistProfile = saved || remember.IsChecked == true;
                    var secret = persistProfile && rememberPassword.IsChecked == true ? password.Text ?? "" : null;
                    Close(new ConnectionResult(profile, browser, node.Children ?? [], persistProfile,
                        secret, hadSavedPassword && secret is null));
                    browser = null;
                }
            }
            catch (Exception error) when (error is DbException or ArgumentException or InvalidOperationException or Win32Exception or
                                          IOException or UnauthorizedAccessException or NotSupportedException)
            {
                message.Text = Tr("Връзката не бе отворена: ") + ServerCertificate.Reason(error, profile.Host);
            }
            finally
            {
                browser?.Disconnect();
                inputs.IsEnabled = connect.IsEnabled = test.IsEnabled = demos.IsEnabled = true;
            }
        }

        TextBox Field(string label, string value, int row, int column = 0, int span = 3)
        {
            var field = new TextBox { Text = value };
            var caption = Ui.Text(label).Use(TextBlock.ForegroundProperty, Ui.Muted);
            if (column > 0)
                caption.Margin = new Thickness(10, 0);
            Avalonia.Automation.AutomationProperties.SetName(field, label);
            Place(caption, row, column, 1);
            Place(field, row, column + 1, span);
            return field;
        }

        void Place(Control control, int row, int column, int span)
        {
            while (inputs.RowDefinitions.Count <= row)
                inputs.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            control.Margin = new Thickness(control.Margin.Left, 0, control.Margin.Right, 8);
            Grid.SetRow(control, row);
            Grid.SetColumn(control, column);
            Grid.SetColumnSpan(control, span);
            inputs.Children.Add(control);
        }

        static Button DemoLink(string label) => new Button { Content = label, Classes = { "link" } }
            .Use(ForegroundProperty, Ui.Accent);
    }
}
