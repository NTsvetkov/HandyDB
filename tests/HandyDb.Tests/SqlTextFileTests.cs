using System.Text;

namespace HandyDb.Tests;

public class SqlTextFileTests
{
    [Fact]
    public void First_save_creates_a_new_file_and_preserves_a_link_on_overwrite()
    {
        var folder = Directory.CreateTempSubdirectory("handy-new-sql-");
        try
        {
            var path = Path.Combine(folder.FullName, "нова.sql");
            var file = SqlTextFile.Write(path, "SELECT 1;", null);
            Assert.False(file.ChangedOnDisk);
            Assert.Equal(file.Text, File.ReadAllText(path));
            Assert.Single(folder.GetFiles());

            if (!OperatingSystem.IsWindows())
            {
                var link = Path.Combine(folder.FullName, "link.sql");
                File.CreateSymbolicLink(link, file.Name);
                SqlTextFile.Write(link, "SELECT 2;", file, checkVersion: true, file.Print);
                Assert.NotNull(new FileInfo(link).LinkTarget);
                Assert.Equal("SELECT 2;", File.ReadAllText(path));
            }
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Fact]
    public void Keeps_the_encoding()
    {
        var folder = Directory.CreateTempSubdirectory("handy-sql-").FullName;
        var path = Path.Combine(folder, "проба.sql");
        try
        {
            File.WriteAllText(path, "SELECT 1;");
            Assert.Equal("UTF-8", SqlTextFile.Read(path).EncodingName);

            byte[] old = [0xCF, 0xF0, 0xE8, 0xE2, 0xE5, 0xF2, 0x0D, 0x0A];
            File.WriteAllBytes(path, old);
            var file = SqlTextFile.Read(path);
            Assert.Equal(("Привет\r\n", "Windows-1251"), (file.Text, file.EncodingName));
            file = SqlTextFile.Write(path, file.Text, file);
            Assert.Equal(old, File.ReadAllBytes(path));
            Assert.False(file.ChangedOnDisk);
            Assert.Equal("UTF-8", SqlTextFile.Write(path, "漢", file).EncodingName);
            Assert.True(file.ChangedOnDisk);

            foreach (var encoding in new Encoding[] { new UTF8Encoding(true), Encoding.Unicode, Encoding.BigEndianUnicode })
            {
                File.WriteAllText(path, "Ж", encoding);
                var bytes = File.ReadAllBytes(path);
                file = SqlTextFile.Read(path);
                Assert.Equal("Ж", file.Text);
                SqlTextFile.Write(path, file.Text, file);
                Assert.Equal(bytes, File.ReadAllBytes(path));
            }

            // Чужда версия със същия размер и време пак се познава, а приетата от човека е само една.
            file = SqlTextFile.Write(path, "SELECT 1;", null);
            var written = File.GetLastWriteTimeUtc(path);
            File.WriteAllText(path, "SELECT 2;");
            File.SetLastWriteTimeUtc(path, written);
            Assert.True(file.ChangedOnDisk);
            Assert.Throws<InvalidOperationException>(() => SqlTextFile.Write(path, "SELECT 3;", file, checkVersion: true, file.Print));
            Assert.Equal("SELECT 2;", File.ReadAllText(path));
            Assert.Equal("SELECT 3;", SqlTextFile.Write(path, "SELECT 3;", file, checkVersion: true, SqlTextFile.PrintOf(path)).Text);
            Assert.Throws<InvalidOperationException>(() => SqlTextFile.Write(path, new string('-', (5 << 20) + 1), null));

            File.WriteAllBytes(path, [1, 0, 2]);
            Assert.Throws<InvalidOperationException>(() => SqlTextFile.Read(path));
            Assert.Single(Directory.GetFiles(folder));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
