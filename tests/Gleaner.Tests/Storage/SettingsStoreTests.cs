using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.Storage;

namespace Gleaner.Tests.Storage;

public sealed class SettingsStoreTests
{
    [Fact]
    public void Load_Missing_ReturnsDefaultsWithoutCreatingFiles()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();

        var settings = SettingsStore.Load(paths);

        var defaults = new AppSettings();
        Assert.Empty(settings.Servers);
        Assert.Equal(defaults.DownloadFolder, settings.DownloadFolder);
        Assert.Equal(defaults.HeaderChunkSize, settings.HeaderChunkSize);
        Assert.Equal(defaults.SegmentRetries, settings.SegmentRetries);
        Assert.NotNull(settings.Window);
        Assert.NotNull(settings.FilterRules);
        Assert.False(File.Exists(paths.SettingsFile));
    }

    [Fact]
    public void SaveThenLoad_RoundtripsEverything_WithDpapiProtectedPassword()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        const string password = "pässwörd \"비밀번호\" 🔑 \\ <&>";

        var server = new ServerConfig
        {
            Name = "Primary",
            Host = "news.example.com",
            Port = 443,
            UseSsl = true,
            AllowInvalidCertificate = true,
            Username = "user@example.com",
            Connections = 30,
            Priority = 0,
            TimeoutSeconds = 90,
            UseHeaderCompression = true,
            SubscribedGroups = { "alt.binaries.test", "alt.binaries.multimedia" },
        };
        server.SetPassword(password);
        var fill = new ServerConfig { Name = "Fill", Host = "fill.example.net", Port = 119, UseSsl = false, Priority = 10, Enabled = false };

        var settings = new AppSettings
        {
            Servers = { server, fill },
            DownloadFolder = @"D:\Usenet\다운로드",
            SubfolderPerJob = false,
            SpeedLimitKBps = 12_345,
            SegmentRetries = 7,
            MinFreeDiskMB = 2048,
            DownloadPar2VolumesOnDemand = false,
            HeaderChunkSize = 50_000,
            HeaderConnections = 8,
            DefaultHeaderCount = 1_000_000,
            HeaderExpireDays = 30,
            FallbackCharset = "euc-kr",
            AutoExtract = false,
            DeleteArchivesAfterExtract = true,
            UnrarPath = @"C:\Tools\UnRAR.exe",
            NzbWatchFolder = @"C:\Watch",
            BinariesOnly = true,
            ListFont = "Malgun Gothic, 10pt",
            Window = new WindowLayout
            {
                X = 10, Y = 20, Width = 1600, Height = 900, Maximized = true, SortColumn = "Date", SortDescending = true,
                ColumnWidths = { ["Subject"] = 500, ["Size"] = 80 },
            },
            FilterRules =
            {
                new FilterRule { GroupPattern = "alt.binaries.*", Field = FilterField.SizeMB, Pattern = ">100", Action = FilterAction.Highlight, Color = "#C00000" },
                new FilterRule { Enabled = false, Field = FilterField.From, Pattern = "/spam.*bot/", Action = FilterAction.Hide },
            },
        };

        SettingsStore.Save(paths, settings);
        string json = File.ReadAllText(paths.SettingsFile);
        Assert.DoesNotContain("pässwörd", json);
        Assert.DoesNotContain("비밀번호", json);
        Assert.Contains("\"ProtectedPassword\": \"dpapi:", json);
        Assert.Contains("\"Field\": \"SizeMB\"", json);

        var loaded = SettingsStore.Load(paths);

        Assert.Equal(2, loaded.Servers.Count);
        var s = loaded.Servers[0];
        Assert.Equal(server.Id, s.Id);
        Assert.Equal(password, s.GetPassword());
        Assert.Equal(server.ProtectedPassword, s.ProtectedPassword);
        Assert.Equal(("Primary", "news.example.com", 443, true, true), (s.Name, s.Host, s.Port, s.UseSsl, s.AllowInvalidCertificate));
        Assert.Equal(("user@example.com", 30, 90, true), (s.Username, s.Connections, s.TimeoutSeconds, s.UseHeaderCompression));
        Assert.Equal(server.SubscribedGroups, s.SubscribedGroups);
        var f = loaded.Servers[1];
        Assert.Equal((fill.Id, 119, false, 10, false), (f.Id, f.Port, f.UseSsl, f.Priority, f.Enabled));
        Assert.Equal("", f.GetPassword());
        Assert.Null(f.ProtectedPassword);

        Assert.Equal(settings.DownloadFolder, loaded.DownloadFolder);
        Assert.Equal((false, 12_345L, 7, 2048L, false), (loaded.SubfolderPerJob, loaded.SpeedLimitKBps, loaded.SegmentRetries, loaded.MinFreeDiskMB, loaded.DownloadPar2VolumesOnDemand));
        Assert.Equal((50_000, 8, 1_000_000, 30, "euc-kr"), (loaded.HeaderChunkSize, loaded.HeaderConnections, loaded.DefaultHeaderCount, loaded.HeaderExpireDays, loaded.FallbackCharset));
        Assert.Equal((false, true, @"C:\Tools\UnRAR.exe", @"C:\Watch"), (loaded.AutoExtract, loaded.DeleteArchivesAfterExtract, loaded.UnrarPath, loaded.NzbWatchFolder));
        Assert.Null(loaded.SevenZipPath);
        Assert.True(loaded.BinariesOnly);
        Assert.Equal("Malgun Gothic, 10pt", loaded.ListFont);
        Assert.Equal((10, 20, 1600, 900, true, "Date", true), (loaded.Window.X, loaded.Window.Y, loaded.Window.Width, loaded.Window.Height, loaded.Window.Maximized, loaded.Window.SortColumn, loaded.Window.SortDescending));
        Assert.Equal(settings.Window.ColumnWidths, loaded.Window.ColumnWidths);
        Assert.Equal(2, loaded.FilterRules.Count);
        var rule = loaded.FilterRules[0];
        Assert.Equal(("alt.binaries.*", FilterField.SizeMB, ">100", FilterAction.Highlight, "#C00000", true), (rule.GroupPattern, rule.Field, rule.Pattern, rule.Action, rule.Color, rule.Enabled));
        Assert.Equal((false, FilterField.From, "/spam.*bot/"), (loaded.FilterRules[1].Enabled, loaded.FilterRules[1].Field, loaded.FilterRules[1].Pattern));
    }

    [Fact]
    public void Load_IgnoresAKeyItDoesNotKnow_AndSaveLeavesItOut()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        Directory.CreateDirectory(paths.DataDir);
        // "Par2Path" is not a setting: it is skipped, and every other value loads as written.
        File.WriteAllText(paths.SettingsFile, """
            {
              "Version": 1,
              "DownloadFolder": "D:\\Usenet",
              "AutoRepair": false,
              "Par2Path": "C:\\Tools\\par2.exe",
              "SevenZipPath": "C:\\Tools\\7-Zip",
              "UnrarPath": "C:\\Tools\\UnRAR.exe",
              "NzbWatchFolder": "C:\\Watch",
              "HeaderChunkSize": 50000
            }
            """);

        var loaded = SettingsStore.Load(paths);

        Assert.Equal((@"D:\Usenet", false, @"C:\Tools\7-Zip", @"C:\Tools\UnRAR.exe", @"C:\Watch", 50_000),
            (loaded.DownloadFolder, loaded.AutoRepair, loaded.SevenZipPath, loaded.UnrarPath, loaded.NzbWatchFolder, loaded.HeaderChunkSize));
        Assert.Empty(Directory.GetFiles(paths.DataDir, "settings.json.corrupt-*"));

        SettingsStore.Save(paths, loaded);
        string json = File.ReadAllText(paths.SettingsFile);
        Assert.DoesNotContain("Par2Path", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"SevenZipPath\"", json);
        Assert.Equal(@"C:\Tools\UnRAR.exe", SettingsStore.Load(paths).UnrarPath);
    }

    [Fact]
    public void Load_ServerWithTheRemovedRetentionDaysKey_LoadsEveryOtherValue_AndSaveLeavesItOut()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        Directory.CreateDirectory(paths.DataDir);
        var id = Guid.NewGuid();
        // Settings saved by older versions have "RetentionDays" on each server, which is no longer a setting: it is
        // skipped, and the server loads with every other value as written.
        File.WriteAllText(paths.SettingsFile, $$"""
            {
              "Version": 1,
              "Servers": [
                {
                  "Id": "{{id}}",
                  "Name": "Primary",
                  "Host": "news.example.com",
                  "Port": 119,
                  "UseSsl": false,
                  "Username": "user@example.com",
                  "Connections": 30,
                  "Priority": 1,
                  "Enabled": false,
                  "TimeoutSeconds": 90,
                  "UseHeaderCompression": true,
                  "RetentionDays": 5000,
                  "SubscribedGroups": [ "alt.binaries.test", "alt.binaries.multimedia" ]
                }
              ],
              "HeaderChunkSize": 50000
            }
            """);

        var loaded = SettingsStore.Load(paths);

        var s = Assert.Single(loaded.Servers);
        Assert.Equal((id, "Primary", "news.example.com", 119, false, "user@example.com"),
            (s.Id, s.Name, s.Host, s.Port, s.UseSsl, s.Username));
        Assert.Equal((30, 1, false, 90, true),
            (s.Connections, s.Priority, s.Enabled, s.TimeoutSeconds, s.UseHeaderCompression));
        Assert.Equal(new[] { "alt.binaries.test", "alt.binaries.multimedia" }, s.SubscribedGroups);
        Assert.Equal(50_000, loaded.HeaderChunkSize);
        Assert.Empty(Directory.GetFiles(paths.DataDir, "settings.json.corrupt-*"));

        SettingsStore.Save(paths, loaded);
        string json = File.ReadAllText(paths.SettingsFile);
        Assert.DoesNotContain("RetentionDays", json, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(id, Assert.Single(SettingsStore.Load(paths).Servers).Id);
    }

    [Fact]
    public void Load_CorruptFile_FallsBackToDefaults_AndKeepsTheBrokenCopy()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        Directory.CreateDirectory(paths.DataDir);
        File.WriteAllText(paths.SettingsFile, "{ \"Servers\": [ { \"Host\": \"news.example.com\", ");

        var settings = SettingsStore.Load(paths);

        Assert.Empty(settings.Servers);
        Assert.Equal(new AppSettings().HeaderChunkSize, settings.HeaderChunkSize);
        Assert.False(File.Exists(paths.SettingsFile));
        Assert.Single(Directory.GetFiles(paths.DataDir, "settings.json.corrupt-*"));
    }

    [Theory]
    [InlineData(0, 1, 0, 1000, 0, 1, 1, 5, 5, 1000, -5, 0)]
    [InlineData(-50, 1, 999, 1000, -1, 1, -1, 5, -9, 1000, -1, 0)]
    [InlineData(1000, 100, 5_000_000, 200_000, 99, 16, 100_000, 600, 999, 1000, 99, 20)]
    [InlineData(8, 8, 20_000, 20_000, 4, 4, 60, 60, 200_000, 200_000, 3, 3)]
    public void Load_ClampsOutOfRangeNumbers(
        int connections, int expectedConnections,
        int chunk, int expectedChunk,
        int headerConnections, int expectedHeaderConnections,
        int timeout, int expectedTimeout,
        int defaultCount, int expectedDefaultCount,
        int retries, int expectedRetries)
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        Directory.CreateDirectory(paths.DataDir);
        File.WriteAllText(paths.SettingsFile, $$"""
            {
              "Servers": [ { "Host": "h", "Connections": {{connections}}, "TimeoutSeconds": {{timeout}} } ],
              "HeaderChunkSize": {{chunk}},
              "HeaderConnections": {{headerConnections}},
              "DefaultHeaderCount": {{defaultCount}},
              "SegmentRetries": {{retries}},
              "SpeedLimitKBps": -1,
              "MinFreeDiskMB": -100,
              "HeaderExpireDays": -3
            }
            """);

        var settings = SettingsStore.Load(paths);

        Assert.Equal(expectedConnections, settings.Servers[0].Connections);
        Assert.Equal(expectedTimeout, settings.Servers[0].TimeoutSeconds);
        Assert.Equal(expectedChunk, settings.HeaderChunkSize);
        Assert.Equal(expectedHeaderConnections, settings.HeaderConnections);
        Assert.Equal(expectedDefaultCount, settings.DefaultHeaderCount);
        Assert.Equal(expectedRetries, settings.SegmentRetries);
        Assert.Equal(0, settings.SpeedLimitKBps);
        Assert.Equal(0, settings.MinFreeDiskMB);
        Assert.Equal(0, settings.HeaderExpireDays);
    }

    [Fact]
    public void Load_RepairsNullsAndBlankValuesFromHandEditing()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        Directory.CreateDirectory(paths.DataDir);
        File.WriteAllText(paths.SettingsFile, """
            {
              "Servers": [ null, { "Name": null, "Host": "  news.example.com  ", "SubscribedGroups": null, "Port": 0, "UseSsl": false },
                           { "Host": "x", "SubscribedGroups": [ "a.b", null, "  ", " a.b ", "c.d", "c.d" ], "Port": 70000, "ProtectedPassword": "" } ],
              "DownloadFolder": "   ",
              "FallbackCharset": null,
              "ListFont": "",
              "BodyFont": null,
              "Window": null,
              "FilterRules": [ null, { "GroupPattern": null, "Pattern": null, "Field": 99, "Action": 42 } ]
            }
            """);

        var settings = SettingsStore.Load(paths);
        var defaults = new AppSettings();

        Assert.Equal(2, settings.Servers.Count);
        var first = settings.Servers[0];
        Assert.Equal("", first.Name);
        Assert.Equal("news.example.com", first.Host);
        Assert.NotNull(first.SubscribedGroups);
        Assert.Empty(first.SubscribedGroups);
        Assert.Equal(119, first.Port);
        var second = settings.Servers[1];
        Assert.Equal(563, second.Port);
        Assert.Equal(new[] { "a.b", "c.d" }, second.SubscribedGroups);
        Assert.Null(second.ProtectedPassword);
        Assert.Equal("", second.GetPassword());

        Assert.Equal(defaults.DownloadFolder, settings.DownloadFolder);
        Assert.Equal(defaults.FallbackCharset, settings.FallbackCharset);
        Assert.Equal(defaults.ListFont, settings.ListFont);
        Assert.Equal(defaults.BodyFont, settings.BodyFont);
        Assert.NotNull(settings.Window);
        Assert.NotNull(settings.Window.ColumnWidths);
        var rule = Assert.Single(settings.FilterRules);
        Assert.Equal("*", rule.GroupPattern);
        Assert.Equal("", rule.Pattern);
        Assert.Equal(FilterField.Subject, rule.Field);
        Assert.Equal(FilterAction.Hide, rule.Action);
    }

    [Fact]
    public void Load_EmptyAndDuplicateServerIds_GetFreshUniqueIds()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        Directory.CreateDirectory(paths.DataDir);
        var kept = Guid.NewGuid();
        File.WriteAllText(paths.SettingsFile, $$"""
            { "Servers": [
                { "Id": "00000000-0000-0000-0000-000000000000", "Host": "a" },
                { "Host": "b", "Id": "{{kept}}" },
                { "Id": "{{kept}}", "Host": "c" },
                { "Id": "00000000-0000-0000-0000-000000000000", "Host": "d" } ] }
            """);

        var settings = SettingsStore.Load(paths);

        Assert.Equal(4, settings.Servers.Count);
        Assert.All(settings.Servers, s => Assert.NotEqual(Guid.Empty, s.Id));
        Assert.Equal(4, settings.Servers.Select(s => s.Id).Distinct().Count());
        Assert.Equal(kept, settings.Servers[1].Id);

        // Ids assigned on load are stable once saved.
        SettingsStore.Save(paths, settings);
        Assert.Equal(settings.Servers.Select(s => s.Id), SettingsStore.Load(paths).Servers.Select(s => s.Id));
    }

    [Fact]
    public void Load_PartialFile_KeepsDefaultsForEverythingElse()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        Directory.CreateDirectory(paths.DataDir);
        File.WriteAllText(paths.SettingsFile, "{ \"segmentRetries\": 9, /* comment */ \"AutoRepair\": false, }");

        var settings = SettingsStore.Load(paths);
        var defaults = new AppSettings();

        Assert.Equal(9, settings.SegmentRetries);
        Assert.False(settings.AutoRepair);
        Assert.Equal(defaults.AutoVerifyPar2, settings.AutoVerifyPar2);
        Assert.Equal(defaults.HeaderConnections, settings.HeaderConnections);
        Assert.Equal(defaults.ListFont, settings.ListFont);
        Assert.Equal(defaults.Window.Width, settings.Window.Width);
        Assert.True(File.Exists(paths.SettingsFile));
    }

    [Fact]
    public void Load_PasswordFromAnotherAccount_YieldsEmptyPasswordInsteadOfThrowing()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        Directory.CreateDirectory(paths.DataDir);
        File.WriteAllText(paths.SettingsFile, """{ "Servers": [ { "Host": "h", "ProtectedPassword": "dpapi:AQAAANCMnd8BFdERjHoAwE/Cl+sBAAAA" } ] }""");

        var settings = SettingsStore.Load(paths);

        Assert.Equal("", settings.Servers[0].GetPassword());
    }

    [Fact]
    public void Load_PasswordsStoredWithoutEncryption_AreEncrypted_AndTheFileIsSavedAtOnce()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        Directory.CreateDirectory(paths.DataDir);
        string encrypted = SecretProtector.Protect("encrypted before");
        File.WriteAllText(paths.SettingsFile, $$"""
            { "Servers": [
                { "Name": "Main", "Host": "news.example.com", "Username": "me", "ProtectedPassword": "typed by hand ü 비밀" },
                { "Host": "fill.example.net", "ProtectedPassword": " DPAPI:no-prefix " },
                { "Host": "kept.example.org", "ProtectedPassword": "{{encrypted}}" },
                { "Host": "none.example.org" } ] }
            """);
        using var log = new AppLog();

        var settings = SettingsStore.Load(paths, log);

        Assert.Equal(new[] { "typed by hand ü 비밀", " DPAPI:no-prefix ", "encrypted before", "" },
            settings.Servers.Select(s => s.GetPassword()));
        Assert.All(settings.Servers.Take(3), s => Assert.True(SecretProtector.IsProtected(s.ProtectedPassword)));
        Assert.Equal(encrypted, settings.Servers[2].ProtectedPassword);
        Assert.Null(settings.Servers[3].ProtectedPassword);

        // Saved at once: no password stays in the file as typed.
        string json = File.ReadAllText(paths.SettingsFile);
        Assert.DoesNotContain("typed by hand", json, StringComparison.Ordinal);
        Assert.DoesNotContain("no-prefix", json, StringComparison.Ordinal);
        Assert.Equal(settings.Servers.Select(s => s.ProtectedPassword), SettingsStore.Load(paths).Servers.Select(s => s.ProtectedPassword));

        // One line names the servers; it holds no password.
        var entry = Assert.Single(log.GetRecent());
        Assert.Equal((LogLevel.Info, "Settings"), (entry.Level, entry.Source));
        Assert.Equal($"The passwords of servers \"Main\", \"fill.example.net\" were stored without encryption in "
            + $"\"{Path.GetFullPath(paths.SettingsFile)}\". They are encrypted now.", entry.Message);
    }

    [Fact]
    public void Load_FileWithEncryptedPasswordsOnly_IsNotSavedAgain()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        Directory.CreateDirectory(paths.DataDir);
        string encrypted = SecretProtector.Protect("secret");
        // A save would drop this comment.
        string text = $$"""
            // Written by hand.
            { "Servers": [ { "Host": "news.example.com", "ProtectedPassword": "{{encrypted}}" }, { "Host": "b" } ] }
            """;
        File.WriteAllText(paths.SettingsFile, text);
        using var log = new AppLog();

        Assert.Equal("secret", SettingsStore.Load(paths, log).Servers[0].GetPassword());

        Assert.Equal(text, File.ReadAllText(paths.SettingsFile));
        Assert.Empty(log.GetRecent());
    }

    [Fact]
    public void Load_PasswordStoredWithoutEncryption_InAFileThatCannotBeSaved_IsEncryptedForTheSession_WithAWarning()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        Directory.CreateDirectory(paths.DataDir);
        const string text = """{ "Servers": [ { "Host": "news.example.com", "ProtectedPassword": "typed by hand" } ] }""";
        File.WriteAllText(paths.SettingsFile, text);
        File.SetAttributes(paths.SettingsFile, FileAttributes.ReadOnly);
        try
        {
            using var log = new AppLog();

            var server = SettingsStore.Load(paths, log).Servers.Single();

            Assert.True(SecretProtector.IsProtected(server.ProtectedPassword));
            Assert.Equal("typed by hand", server.GetPassword());
            Assert.Equal(text, File.ReadAllText(paths.SettingsFile));
            Assert.False(File.Exists(paths.SettingsFile + ".tmp"));
            var entry = Assert.Single(log.GetRecent());
            Assert.Equal((LogLevel.Warning, "Settings"), (entry.Level, entry.Source));
            Assert.StartsWith($"The password of server \"news.example.com\" was stored without encryption in "
                + $"\"{Path.GetFullPath(paths.SettingsFile)}\". The file could not be saved: ", entry.Message, StringComparison.Ordinal);
            Assert.EndsWith(". The encrypted password is written the next time the settings are saved.", entry.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("typed by hand", entry.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.SetAttributes(paths.SettingsFile, FileAttributes.Normal);
        }
    }

    [Fact]
    public void Normalize_IsIdempotentAndReturnsSameInstance()
    {
        var settings = new AppSettings { HeaderChunkSize = 1, Servers = { new ServerConfig { Id = Guid.Empty, Connections = 0 } } };
        var normalized = SettingsStore.Normalize(settings);
        Assert.Same(settings, normalized);
        var id = settings.Servers[0].Id;
        SettingsStore.Normalize(settings);
        Assert.Equal(id, settings.Servers[0].Id);
        Assert.Equal(1000, settings.HeaderChunkSize);
        Assert.Equal(1, settings.Servers[0].Connections);
    }

    [Fact]
    public void Save_CreatesDataFolder_AndLeavesNoTemporaryFile()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        SettingsStore.Save(paths, new AppSettings());
        Assert.True(File.Exists(paths.SettingsFile));
        Assert.False(File.Exists(paths.SettingsFile + ".tmp"));
        Assert.Throws<ArgumentNullException>(() => SettingsStore.Save(paths, null!));
        Assert.Throws<ArgumentNullException>(() => SettingsStore.Load(null!));
    }
}
