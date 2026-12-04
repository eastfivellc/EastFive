using System.Collections.Concurrent;

using Xunit;

using EastFive.Azure.Communications;
using EastFive.Azure.Persistence.AzureStorageTables;

namespace EastFive.Azure.Tests.Communications;

/// <summary>
/// Saving a call's recording state is followed by the call sequence (placing calls, adding
/// participants), so the callback that starts it must run once per save, with the document
/// that was saved. On a write conflict the storage driver reruns the update and keeps the
/// rerun's answer, but lets the first attempt finish too. Storage is Azurite.
/// </summary>
public class RecordingStateUpdateTests
{
    private const int Rounds = 10;
    private const int Concurrent = 8;

    public RecordingStateUpdateTests()
    {
        TestConfiguration.Ensure();
    }

    [Fact]
    public async Task ConcurrentSavesToOneCall_EachRunTheirCallbackOnce()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var phoneCallRef = await SeedCallAsync();
            var callbacks = new ConcurrentDictionary<string, int>();
            var savedRecordingIds = new ConcurrentBag<(string expected, string saved)>();

            await Task.WhenAll(Enumerable.Range(0, Concurrent).Select(i => Task.Run(() =>
            {
                var recordingId = $"recording-{i}";
                return AcsPhoneCall.SaveRecordingStateAsync(phoneCallRef,
                    current =>
                    {
                        current.recordingId = recordingId;
                        current.recordingState = RecordingState.Starting;
                        return current;
                    },
                    onSaved: saved =>
                    {
                        callbacks.AddOrUpdate(recordingId, 1, (_, count) => count + 1);
                        savedRecordingIds.Add((recordingId, saved.recordingId));
                        return true;
                    },
                    onNotFound: () => false);
            })));

            Assert.Equal(Concurrent, callbacks.Values.Sum());
            Assert.All(callbacks.Values, count => Assert.Equal(1, count));
            Assert.All(savedRecordingIds, pair => Assert.Equal(pair.expected, pair.saved));
        }
    }

    [Fact]
    public async Task SavingToAMissingCall_ReportsNotFound()
    {
        var called = 0;
        var outcome = await AcsPhoneCall.SaveRecordingStateAsync(
            Guid.NewGuid().AsRef<AcsPhoneCall>(),
            current => current,
            onSaved: saved => { Interlocked.Increment(ref called); return "saved"; },
            onNotFound: () => "not-found");

        Assert.Equal("not-found", outcome);
        Assert.Equal(0, called);
    }

    private static async Task<IRef<AcsPhoneCall>> SeedCallAsync()
    {
        var phoneCall = new AcsPhoneCall
        {
            acsPhoneCallRef = Guid.NewGuid().AsRef<AcsPhoneCall>(),
            serverCallId = "server-call-" + Guid.NewGuid().ToString("N"),
            participants = Array.Empty<AcsCallParticipant>(),
        };
        Assert.True(await phoneCall.StorageCreateAsync(created => true, onAlreadyExists: () => false));
        return phoneCall.acsPhoneCallRef;
    }
}
