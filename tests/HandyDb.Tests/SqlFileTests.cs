using System.Text;

namespace HandyDb.Tests;

public sealed class SqlFileTests
{
    [Theory]
    [InlineData(65001)]
    [InlineData(1200)]
    [InlineData(1201)]
    [InlineData(12000)]
    [InlineData(12001)]
    public void A_byte_order_mark_does_not_allow_damaged_dump_data(int codePage)
    {
        var path = Path.GetTempFileName();
        try
        {
            var encoding = Encoding.GetEncoding(codePage);
            const string sql = "INSERT INTO t VALUES ('Ж�')";
            File.WriteAllText(path, sql + ";", encoding);
            using (var reader = new SqlFileReader(path))
                Assert.Equal(sql, reader.Next()?.Text);

            var bytes = File.ReadAllBytes(path);
            // Повреден знак в самия текст или недовършен последен знак в коментар.
            if (codePage == 65001)
                bytes[encoding.GetPreamble().Length + "INSERT INTO t VALUES ('".Length] = 0xff;
            else
                bytes = [.. bytes, .. encoding.GetBytes("-- "), 0x41];
            File.WriteAllBytes(path, bytes);
            using var broken = new SqlFileReader(path);
            Assert.Throws<FormatException>(() =>
            {
                while (broken.Next() is not null) { }
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Reads_foreign_dumps_and_refuses_to_leave_the_chosen_database()
    {
        var file = Scan("""
            /*M!999999\- enable the sandbox mode */
            -- MariaDB dump; не е команда
            /*!40101 SET @OLD_SQL_MODE=@@SQL_MODE, SQL_MODE='NO_AUTO_VALUE_ON_ZERO' */;
            DROP TABLE IF EXISTS `a;b`;
            CREATE TABLE `a;b` (`x` text COMMENT 'it''s; \'ok\''); # край
            INSERT INTO `a;b` VALUES ('-- ; \\'),(' /* ');
            DELIMITER ;;
            /*!50003 CREATE*/ /*!50017 DEFINER=`root`@`localhost`*/ /*!50003 TRIGGER `t` BEFORE INSERT ON `a;b` FOR EACH ROW BEGIN SET @a = 1; END */;;
            DELIMITER ;
            /*!50001 CREATE ALGORITHM=UNDEFINED */
            /*!50013 DEFINER=`root`@`localhost` SQL SECURITY DEFINER */
            /*!50001 VIEW `v` AS select 1 AS `x` */;
            """);
        Assert.Equal(["TABLE a;b", "TRIGGER t", "VIEW v"], file.Objects.Select(item => $"{item.Created} {item.Name}"));
        Assert.Equal(6, file.Statements);

        foreach (var sql in new[] { "USE other;", "DROP DATABASE x;", "DROP TABLE a, b;", "INSERT INTO other.t VALUES (1);", "SET GLOBAL x = 1;",
            "ALTER TABLE a RENAME other.a;", "DELETE FROM a;", "CREATE TABLE a (x int)", "INSERT INTO a VALUES ('край", SqlFile.Header + "\nCREATE TABLE a (x int);" })
            Assert.Throws<FormatException>(() => Scan(sql));
    }

    private static SqlFile Scan(string sql)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, sql);
            return SqlFile.Scan(path, new Progress<TransferProgress>(), default);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
