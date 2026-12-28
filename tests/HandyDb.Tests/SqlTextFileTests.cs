using System.Text;

namespace HandyDb.Tests;

public class SqlTextFileTests
{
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
