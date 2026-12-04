using Xunit;

using EastFive;
using EastFive.Persistence;
using EastFive.Persistence.Azure.StorageTables;
using EastFive.Azure.Persistence.AzureStorageTables;

namespace EastFive.Azure.Tests;

/// <summary>A table whose <see cref="value"/> is unique across rows.</summary>
[StorageTable]
public class UniqueValueProbe : IReferenceable
{
    public Guid id => probeRef.id;

    [RowKey]
    [RowKeyPrefix(Characters = 2)]
    public IRef<UniqueValueProbe> probeRef = default!;

    [ETag]
    public string eTag = default!;

    [Storage]
    [StorageConstraintUnique]
    public string value = default!;
}

/// <summary>
/// Changing a <see cref="StorageConstraintUniqueAttribute"/> member claims the new value and
/// releases the old one. When several rows change to the same new value at once, one claim
/// wins; the others must keep their old value, and that value must stay claimed. Storage is
/// Azurite.
/// </summary>
public class StorageConstraintUniqueUpdateTests
{
    private const int Rounds = 10;
    private const int Concurrent = 8;

    public StorageConstraintUniqueUpdateTests() => TestConfiguration.Ensure();

    [Fact]
    public async Task ConcurrentChangesToOneValue_OneWins_AndTheOthersKeepTheirValues()
    {
        var unprotected = 0;
        for (var round = 0; round < Rounds; round++)
        {
            var probes = await Task.WhenAll(Enumerable.Range(0, Concurrent)
                .Select(_ => CreateAsync(UniqueText())));
            Assert.All(probes, probe => Assert.NotNull(probe));
            var contested = UniqueText();

            var changed = await Task.WhenAll(probes.Select(probe => Task.Run(() =>
                ChangeValueAsync(probe!.probeRef, contested))));

            Assert.Equal(1, changed.Count(c => c));

            // The contested value belongs to the winner alone.
            Assert.Null(await CreateAsync(contested));

            for (var i = 0; i < Concurrent; i++)
            {
                var stored = await probes[i]!.probeRef.StorageGetAsync(p => p, () => default(UniqueValueProbe)!);
                if (changed[i])
                {
                    Assert.Equal(contested, stored.value);
                    // The winner's old value was released.
                    Assert.NotNull(await CreateAsync(probes[i]!.value));
                    continue;
                }

                Assert.Equal(probes[i]!.value, stored.value);
                // A row that did not change keeps its value to itself.
                if (await CreateAsync(probes[i]!.value) is not null)
                    unprotected++;
            }
        }
        Assert.Equal(0, unprotected);
    }

    [Fact]
    public async Task ChangingToAValueAnotherRowHolds_FailsAndKeepsTheOldValue()
    {
        var holder = await CreateAsync(UniqueText());
        var other = await CreateAsync(UniqueText());

        Assert.False(await ChangeValueAsync(other!.probeRef, holder!.value));

        Assert.Null(await CreateAsync(other.value));
        Assert.Null(await CreateAsync(holder.value));
    }

    [Fact]
    public async Task ChangingToAFreeValue_ReleasesTheOldOne()
    {
        var probe = await CreateAsync(UniqueText());
        var newValue = UniqueText();

        Assert.True(await ChangeValueAsync(probe!.probeRef, newValue));

        Assert.Null(await CreateAsync(newValue));
        Assert.NotNull(await CreateAsync(probe.value));
    }

    private static string UniqueText() => Guid.NewGuid().ToString("N");

    /// <summary>The created row, or null when its value is already taken.</summary>
    private static async Task<UniqueValueProbe?> CreateAsync(string value)
    {
        var probe = new UniqueValueProbe
        {
            probeRef = Guid.NewGuid().AsRef<UniqueValueProbe>(),
            value = value,
        };
        var created = await probe.StorageCreateAsync(
            created => true,
            onAlreadyExists: () => false,
            StorageConstraintUniqueAttribute.ModificationFailure<UniqueValueProbe, bool>(p => p.value, () => false));
        return created ? probe : null;
    }

    private static Task<bool> ChangeValueAsync(IRef<UniqueValueProbe> probeRef, string value) =>
        probeRef.StorageUpdateAsync2(
            current =>
            {
                current.value = value;
                return current;
            },
            updated => true,
            () => false,
            new[] { StorageConstraintUniqueAttribute.ModificationFailure<UniqueValueProbe, bool>(p => p.value, () => false) });
}
