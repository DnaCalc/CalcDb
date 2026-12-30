namespace CalcDb.Storage.Tests;

/// <summary>
/// Perf-3 C-5 invariant tests: every mutation of <see cref="PageCache"/>'s current page bindings
/// (<c>PublishReuse</c>, <c>PublishBindings</c>, <c>RefreshFromFile</c>, and live rollback restoration)
/// unconditionally advances <see cref="PageCache.PublishedSerial"/> under <c>_latch</c>, even when zero
/// <see cref="ReadView"/> instances are registered, so lock-free serial-checked holds never read stale bytes.
/// </summary>
public sealed class PageCachePublishSerialInvariantTests
{
    private const int PageSize = 4096;
    private static readonly LockerId LockerA = new(1);

    private static byte[] Filled(byte value)
    {
        byte[] bytes = new byte[PageSize];
        bytes.AsSpan().Fill(value);
        return bytes;
    }

    [Fact]
    public void PublishReuse_advances_PublishedSerial_and_CurrentImage_with_zero_and_active_views()
    {
        using var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, 8);
        ulong page = 5;

        // Warm page 5 with 0 active views.
        using (PinLeaseResult initial = cache.PinLease(page))
        {
            Assert.True(initial.Succeeded);
            Assert.Equal(ControlledFile.Marker(page), initial.Bytes[0]);
        }

        Assert.Equal(0, cache.Counters.RegisteredViews);
        ulong serialBeforeZeroViews = cache.PublishedSerial;
        ImageId imageBeforeZeroViews = cache.CurrentImage(page);

        file.Set(page, Filled(0xA1));
        cache.PublishReuse(page);

        Assert.True(cache.PublishedSerial > serialBeforeZeroViews);
        Assert.NotEqual(imageBeforeZeroViews, cache.CurrentImage(page));
        using (PinLeaseResult afterZeroViews = cache.PinLease(page))
        {
            Assert.True(afterZeroViews.Succeeded);
            Assert.Equal(0xA1, afterZeroViews.Bytes[0]);
        }

        // Repeat with >= 1 active views registered.
        using (ReadView view = cache.RegisterView().View!)
        {
            Assert.Equal(1, cache.Counters.RegisteredViews);
            ulong serialBeforeWithView = cache.PublishedSerial;
            ImageId imageBeforeWithView = cache.CurrentImage(page);

            file.Set(page, Filled(0xB2));
            cache.PublishReuse(page);

            Assert.True(cache.PublishedSerial > serialBeforeWithView);
            Assert.NotEqual(imageBeforeWithView, cache.CurrentImage(page));

            using PinLeaseResult fresh = cache.PinLease(page);
            Assert.True(fresh.Succeeded);
            Assert.Equal(0xB2, fresh.Bytes[0]);

            // Active view retains the pre-reuse image.
            using PinLeaseResult oldViewPin = view.PinLease(page);
            Assert.True(oldViewPin.Succeeded);
            Assert.Equal(0xA1, oldViewPin.Bytes[0]);
        }

        Conservation.Settled(cache);
    }

    [Fact]
    public void PublishBindings_and_RefreshFromFile_advance_PublishedSerial_when_CurrentImage_changes()
    {
        using var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, 8);
        ulong page = 7;

        using (PinLeaseResult initial = cache.PinLease(page))
        {
            Assert.True(initial.Succeeded);
            Assert.Equal(ControlledFile.Marker(page), initial.Bytes[0]);
        }

        // PublishBindings via cache.Publish.
        ulong serialBeforePublish = cache.PublishedSerial;
        ImageId imageBeforePublish = cache.CurrentImage(page);
        using (PrivateOverlay overlay = cache.CreateOverlay(LockerA))
        {
            Assert.True(overlay.Edit(page, new WholePage(Filled(0xC3))).Succeeded);
            Assert.True(cache.Publish(overlay, file).Succeeded);
        }
        Assert.True(cache.PublishedSerial > serialBeforePublish);
        Assert.NotEqual(imageBeforePublish, cache.CurrentImage(page));

        // RefreshFromFile after an external backing update.
        ulong serialBeforeRefresh = cache.PublishedSerial;
        ImageId imageBeforeRefresh = cache.CurrentImage(page);
        file.Set(page, Filled(0xD4));
        ExternalInvalidationReceipt receipt = cache.RefreshFromFile([page]);
        Assert.False(receipt.SessionClosed);
        Assert.True(cache.PublishedSerial > serialBeforeRefresh);
        Assert.NotEqual(imageBeforeRefresh, cache.CurrentImage(page));

        using (PinLeaseResult afterRefresh = cache.PinLease(page))
        {
            Assert.True(afterRefresh.Succeeded);
            Assert.Equal(0xD4, afterRefresh.Bytes[0]);
        }

        Conservation.Settled(cache);
    }

    [Fact]
    public void Simulated_serial_guarded_hold_never_reads_stale_bytes_across_PublishReuse_RefreshFromFile_and_PublishBindings()
    {
        using var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, 8);
        ulong page = 9;

        PagePinLease heldLease = default;
        ulong validatedSerial = 0;
        bool hasValidated = false;

        byte ReadViaSerialGuardedHold()
        {
            ulong serialBefore = cache.PublishedSerial;
            if (heldLease.IsHeld)
            {
                if (hasValidated && serialBefore == validatedSerial)
                {
                    return heldLease.Bytes[0];
                }
                if (heldLease.Image == cache.CurrentImage(page))
                {
                    validatedSerial = serialBefore;
                    hasValidated = true;
                    return heldLease.Bytes[0];
                }
                heldLease.Dispose();
            }
            PinLeaseResult pinned = cache.PinLease(page);
            Assert.True(pinned.Succeeded);
            heldLease = pinned.TakeLease();
            validatedSerial = serialBefore;
            hasValidated = true;
            return heldLease.Bytes[0];
        }

        try
        {
            // Initial read at serial 0.
            Assert.Equal(ControlledFile.Marker(page), ReadViaSerialGuardedHold());
            Assert.Equal(ControlledFile.Marker(page), ReadViaSerialGuardedHold());

            // PublishReuse with 0 active views must force revalidation and pick up the reused page.
            file.Set(page, Filled(0x41));
            cache.PublishReuse(page);
            Assert.Equal(0x41, ReadViaSerialGuardedHold());

            // RefreshFromFile must force revalidation and pick up the refreshed bytes.
            file.Set(page, Filled(0x52));
            cache.RefreshFromFile([page]);
            Assert.Equal(0x52, ReadViaSerialGuardedHold());

            // PublishBindings must force revalidation and pick up the published bytes.
            using (PrivateOverlay overlay = cache.CreateOverlay(LockerA))
            {
                Assert.True(overlay.Edit(page, new WholePage(Filled(0x63))).Succeeded);
                Assert.True(cache.Publish(overlay, file).Succeeded);
            }
            Assert.Equal(0x63, ReadViaSerialGuardedHold());
        }
        finally
        {
            heldLease.Dispose();
        }

        Conservation.Settled(cache);
    }

    [Fact]
    public void CompleteLiveRollback_advances_PublishedSerial_when_restoring_entries()
    {
        using var file = new ControlledFile(PageSize);
        var cache = new PageCache(file, 1, PageSize, 16);
        cache.NoteExtent(file.Extent / PageSize);

        file.FailWrites = page => page == 18;
        using (PrivateOverlay a = cache.CreateOverlay(LockerA))
        {
            Assert.True(a.Edit(17, new WholePage(Filled(0xA1))).Succeeded);
            Assert.True(a.Edit(18, new WholePage(Filled(0xA2))).Succeeded);

            PublicationAttempt attempt = cache.BeginPublication(a).Attempt!;
            var options = new PublicationOptions { RetainBeforeImages = true };
            Assert.True(attempt.PrepareToDetached(retainBeforeImages: true).Succeeded);
            Assert.False(attempt.Write(file, options).Succeeded);
            Assert.Equal(PublicationStep.NeedsResolution, attempt.Step);

            file.FailWrites = _ => false;
            ulong serialBeforeRollback = cache.PublishedSerial;
            PublicationOutcome rbOutcome = cache.ResolveLiveRollback(attempt, file);
            Assert.True(rbOutcome.Succeeded);
            Assert.True(cache.PublishedSerial > serialBeforeRollback);
        }

        Conservation.Settled(cache);
    }
}
