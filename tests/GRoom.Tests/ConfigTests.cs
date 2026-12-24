using GRoom.Config;
using Microsoft.Extensions.Configuration;

namespace GRoom.Tests;

public class ConfigStoreTests
{
    [Fact]
    public void Masked_password_is_never_returned_and_survives_a_round_trip()
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path);
        store.Update(c => c.Cameras[0].Password = "s3cret");

        var masked = store.GetMasked();
        Assert.Equal(ConfigStore.Mask, masked.Cameras[0].Password);
        Assert.Equal("", masked.Cameras[1].Password);

        masked.RoomName = "Berlin";
        store.Save(masked);
        Assert.Equal("s3cret", store.Current.Cameras[0].Password);
        Assert.Equal("Berlin", new ConfigStore(dir.Path).Current.RoomName);
        Assert.Equal("s3cret", new ConfigStore(dir.Path).Current.Cameras[0].Password);
    }

    [Fact]
    public void Password_can_be_changed_and_cleared()
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path);
        store.Update(c => c.Cameras[0].Password = "old");
        store.Update(c => c.Cameras[0].Password = "new");
        Assert.Equal("new", store.Current.Cameras[0].Password);
        store.Update(c => c.Cameras[0].Password = "");
        Assert.Equal("", store.Current.Cameras[0].Password);
    }

    [Fact]
    public void Mask_for_an_unknown_camera_is_not_stored_as_password()
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path);
        store.Update(c => c.Cameras.Add(new CameraConfig { Id = "x", Device = "/dev/video12", Password = ConfigStore.Mask }));
        Assert.Equal("", store.Current.Cameras.Single(c => c.Id == "x").Password);
    }

    [Fact]
    public void Write_is_atomic_and_private()
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path);
        File.WriteAllText(dir.File("config.json.tmp"), "left over from a crash");
        store.Update(c => c.RoomName = "Paris");

        Assert.False(File.Exists(dir.File("config.json.tmp")));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(dir.File("config.json")));
    }

    [Fact]
    public void Current_is_a_copy()
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path);
        store.Current.RoomName = "changed";
        Assert.NotEqual("changed", store.Current.RoomName);
    }

    [Fact]
    public void Broken_file_is_kept_as_backup()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.File("config.json"), "{ not json");
        var store = new ConfigStore(dir.Path);

        Assert.NotNull(store.LoadWarning);
        Assert.Equal("{ not json", File.ReadAllText(Assert.Single(Directory.GetFiles(dir.Path, "config.json.broken-*"))));
        Assert.Equal(3, store.Current.Screens.Count);
    }

    [Fact]
    public void Config_file_can_live_elsewhere_and_nulls_are_tolerated()
    {
        using var dir = new TempDir();
        var file = dir.File("etc/room.json");
        Directory.CreateDirectory(dir.File("etc"));
        File.WriteAllText(file, """{ "roomName": "Oslo", "cameras": null, "info": null }""");
        var store = new ConfigStore(dir.File("data"), file);
        Assert.Equal("Oslo", store.Current.RoomName);
        Assert.Empty(store.Current.Cameras);
        Assert.NotNull(store.Current.Info);
    }

    [Fact]
    public void Validate_finds_conflicts()
    {
        Assert.Null(RoomConfig.CreateDefault().Validate());
        var c = RoomConfig.CreateDefault();
        c.Screens[1].DebugPort = c.Screens[0].DebugPort;
        Assert.Contains("Debug ports", c.Validate());
        c = RoomConfig.CreateDefault();
        c.Screens[1].Role = c.Screens[0].Role;
        Assert.Contains("role", c.Validate());
        c = RoomConfig.CreateDefault();
        c.Cameras[1].Device = c.Cameras[0].Device;
        Assert.Contains("devices", c.Validate());
    }
}

public class RtspUrlTests
{
    [Fact]
    public void Fills_placeholders_and_escapes_credentials()
    {
        var cam = new CameraConfig { Ip = "10.0.0.5", Port = 8554, Username = "ad min", Password = "p@ss:w/rd#1", RtspUrl = "rtsp://{user}:{pass}@{ip}:{port}/live" };
        var url = cam.BuildRtspUrl();
        Assert.Equal("rtsp://ad%20min:p%40ss%3Aw%2Frd%231@10.0.0.5:8554/live", url);
        Assert.Equal("10.0.0.5", new Uri(url).Host);
    }

    [Fact]
    public void Password_that_looks_like_a_placeholder_is_not_expanded() =>
        Assert.Contains(":%7Bip%7D@10.0.0.5", new CameraConfig { Ip = "10.0.0.5", Password = "{ip}" }.BuildRtspUrl());

    [Fact]
    public void Without_credentials_the_user_info_is_dropped() =>
        Assert.Equal("rtsp://10.0.0.5:554/stream1", new CameraConfig { Ip = "10.0.0.5", Username = "", Password = "" }.BuildRtspUrl());
}

public class AppEnvironmentTests
{
    private static AppEnvironment Resolve(Dictionary<string, string?> env, string envFile = "", string? cli = null) =>
        AppEnvironment.Resolve(env.GetValueOrDefault, AppEnvironment.ParseEnvFile(envFile), new ConfigurationBuilder().Build(), cli);

    [Fact]
    public void Defaults()
    {
        var e = Resolve(new());
        Assert.Equal("/var/lib/g-room", e.DataDir);
        Assert.Equal("/var/lib/g-room/config.json", e.ConfigFile);
        Assert.Equal("http://0.0.0.0:5080", e.Urls);
        Assert.Equal(5080, e.LocalPort);
        Assert.Null(e.AdminPassword);
    }

    [Fact]
    public void New_names_win_over_legacy_names_and_env_file()
    {
        var file = "GROOM_ADMIN_PASSWORD=file\nGROOM_DATA=/file\n";
        Assert.Equal("file", Resolve(new(), file).AdminPassword);
        Assert.Equal("old", Resolve(new() { ["MEETROOM_ADMIN_PASSWORD"] = "old" }, file).AdminPassword);
        var e = Resolve(new() { ["MEETROOM_ADMIN_PASSWORD"] = "old", ["GROOM_ADMIN_PASSWORD"] = "new", ["MEETROOM_DATA"] = "/legacy", ["GROOM_CONFIG_FILE"] = "/etc/room.json" }, file);
        Assert.Equal("new", e.AdminPassword);
        Assert.Equal("/legacy", e.DataDir);
        Assert.Equal("/etc/room.json", e.ConfigFile);
    }

    [Fact]
    public void Env_file_syntax()
    {
        var v = AppEnvironment.ParseEnvFile("# comment\n; other\n\nA=1\r\nB=\"with space\"\nC='x=y'\nbroken\nD=\n");
        Assert.Equal(new Dictionary<string, string> { ["A"] = "1", ["B"] = "with space", ["C"] = "x=y", ["D"] = "" }, v);
    }

    [Fact]
    public void Url_precedence()
    {
        var env = new Dictionary<string, string?> { ["GROOM_URLS"] = "http://*:6000", ["ASPNETCORE_URLS"] = "http://*:7000" };
        Assert.Equal(6000, Resolve(env).LocalPort);
        Assert.Equal(8000, Resolve(env, cli: "http://localhost:8000").LocalPort);
        env.Remove("GROOM_URLS");
        Assert.Equal(7000, Resolve(env).LocalPort);
    }

    [Theory]
    [InlineData("http://0.0.0.0:5080", 5080)]
    [InlineData("https://+:5443;http://+:5081/", 5081)]
    [InlineData("http://[::]:9000", 9000)]
    [InlineData("http://localhost", 80)]
    public void Port_of_urls(string urls, int port) => Assert.Equal(port, AppEnvironment.PortOf(urls));
}
