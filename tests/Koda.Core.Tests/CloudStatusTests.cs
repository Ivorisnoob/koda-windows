using System.Text.Json.Nodes;
using Koda.Core.Cloud;

namespace Koda.Core.Tests;

public class CloudStatusTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000);

    // The shape the shared client's account.info gives (client/src/account.rs, devices()).
    private static JsonObject Info() => JsonNode.Parse("""
        {"origin":"https://cloud.example","device_id":"aa","devices":[
          {"device_id":"aa","name":"Desk PC","platform":"windows","added_seq":1,"added_ms":1700000000000,"active":true,"this_device":true},
          {"device_id":"bb","name":"Phone","platform":"android","added_seq":2,"added_ms":1700000100000,"active":true,"this_device":false},
          {"device_id":"cc","name":"Old iPad","platform":"ios","added_seq":3,"added_ms":1700000200000,"active":false,"this_device":false},
          {"device_id":"dd","name":null,"platform":"macos","added_seq":4,"added_ms":0,"active":true,"this_device":false}]}
        """)!.AsObject();

    [Fact]
    public void Devices_leave_out_removed_ones_and_know_this_one()
    {
        var devices = CloudDevice.Read(Info());
        Assert.Equal(["aa", "bb", "dd"], devices.Select(d => d.Id));
        Assert.True(devices[0].IsThisDevice);
        Assert.False(devices[1].IsThisDevice);
        Assert.Equal("Mac", devices[2].Label);
        Assert.Null(devices[2].Added);
        Assert.Equal("Koda for Android", devices[1].App);
    }

    [Fact]
    public void A_device_unseen_for_90_days_is_stale_but_never_this_one()
    {
        var devices = CloudDevice.Read(Info());
        Assert.True(devices[1].IsStale(Now.AddDays(-91), Now));
        Assert.False(devices[1].IsStale(Now.AddDays(-10), Now));
        Assert.True(devices[1].IsStale(null, Now)); // Never seen: counts from when it was added.
        Assert.False(devices[0].IsStale(Now.AddDays(-400), Now));
        Assert.False(devices[2].IsStale(null, Now)); // No date to go by.
    }

    [Fact]
    public void Plan_reads_usage_and_limits()
    {
        var plan = CloudPlan.Read(JsonNode.Parse("""
            {"plan":"free","limits":{"devices":5,"restore_days":30,"blob_bytes":0,"sync_bytes":52428800},
             "usage":{"devices":3,"blob_bytes":0,"sync_bytes":13107200},"read_only":false,
             "devices_seen":[{"device_id":"bb","last_seen_ms":1700000500000}]}
            """)!.AsObject());
        Assert.Equal("Free", plan.Name);
        Assert.Equal(0.25, plan.StorageFraction, 3);
        Assert.Equal(5, plan.DeviceLimit);
        Assert.Equal(30, plan.RestoreDays);
        Assert.False(plan.ReadOnly);
        Assert.True(plan.HasRoomForDevice(3));
        Assert.False(plan.HasRoomForDevice(5) && plan.Devices >= 5);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1700000500000), plan.LastSeen["bb"]);
    }

    [Fact]
    public void Sizes_are_in_binary_units()
    {
        Assert.Equal("50 MB", CloudPlan.Size(50L << 20));
        Assert.Equal("512 B", CloudPlan.Size(512));
        Assert.Equal(1.5.ToString("0.0") + " MB", CloudPlan.Size(3L << 19));
    }

    [Fact]
    public void Sync_runs_every_five_minutes_and_half_a_minute_after_a_change()
    {
        var pace = new CloudSyncPace();
        Assert.True(pace.Due(Now)); // Never synced.
        pace.Synced(Now, Now);
        Assert.False(pace.Due(Now.AddMinutes(4)));
        Assert.True(pace.Due(Now.AddMinutes(5)));

        pace.Changed(Now.AddSeconds(10));
        pace.Changed(Now.AddSeconds(25)); // A run of changes waits from the first.
        Assert.False(pace.Due(Now.AddSeconds(39)));
        Assert.True(pace.Due(Now.AddSeconds(40)));
        pace.Synced(Now.AddSeconds(41), Now.AddSeconds(40));
        Assert.False(pace.Due(Now.AddSeconds(80)));

        pace.Hinted(Now.AddSeconds(81));
        Assert.True(pace.Due(Now.AddSeconds(81)));
        pace.Synced(Now.AddSeconds(83), Now.AddSeconds(80)); // Began before the hint: it stands.
        Assert.True(pace.Due(Now.AddSeconds(84)));
        pace.Synced(Now.AddSeconds(86), Now.AddSeconds(84));
        Assert.False(pace.Due(Now.AddSeconds(87)));
    }

    [Fact]
    public void A_change_during_a_sync_gets_its_own_sync()
    {
        var pace = new CloudSyncPace();
        pace.Synced(Now, Now);
        pace.Changed(Now.AddSeconds(5));
        pace.Synced(Now.AddSeconds(6), Now.AddSeconds(4)); // Started before the change.
        Assert.True(pace.Due(Now.AddSeconds(36)));
    }

    [Fact]
    public void A_failing_sync_waits_longer_each_time()
    {
        var pace = new CloudSyncPace();
        Assert.True(pace.Due(Now)); // Never synced.
        pace.Failed(Now);
        Assert.False(pace.Due(Now.AddSeconds(25)));
        Assert.True(pace.Due(Now.AddSeconds(30)));
        pace.Failed(Now.AddSeconds(30));
        Assert.False(pace.Due(Now.AddSeconds(89)));
        Assert.True(pace.Due(Now.AddSeconds(90)));
        for (var i = 0; i < 10; i++) pace.Failed(Now);
        Assert.False(pace.Due(Now.AddMinutes(4)));
        Assert.True(pace.Due(Now.AddMinutes(5))); // Never longer than the usual turn.

        pace.Hinted(Now.AddMinutes(1)); // A hint doesn't cut the wait short.
        Assert.False(pace.Due(Now.AddMinutes(2)));
        pace.Synced(Now.AddMinutes(5), Now.AddMinutes(5));
        pace.Changed(Now.AddMinutes(6));
        Assert.True(pace.Due(Now.AddMinutes(6).AddSeconds(30))); // Back to the usual pace.
    }

    [Fact]
    public void Words_match_whole_or_by_their_start()
    {
        var list = new CloudWordList(["abandon", "ability", "able", "about", "absent", "absorb", "zoo"]);
        Assert.Equal("abandon", list.Match("Abandon "));
        Assert.Equal("abandon", list.Match("aban"));
        Assert.Null(list.Match("ab")); // Too short to tell.
        Assert.Equal("able", list.Match("abl"));
        Assert.Null(list.Match("abs")); // Starts two words.
        Assert.Equal("zoo", list.Match("zoo"));
        Assert.Null(list.Match("zebra"));
    }

    [Fact]
    public void Pasted_words_split_however_they_were_written()
    {
        Assert.Equal(["apple", "banana", "cherry"], CloudWordList.Split("1. apple 2. banana\n3) cherry"));
        Assert.Equal(["apple", "banana"], CloudWordList.Split("apple, banana"));
    }
}
