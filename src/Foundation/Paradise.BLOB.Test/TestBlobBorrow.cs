using System.Runtime.CompilerServices;

namespace Paradise.BLOB.Test;

public class TestBlobBorrow
{
    private static byte[] Bytes(int value) => BitConverter.GetBytes(value);

    [Test]
    public unsafe void a_borrow_reads_and_writes_the_owner_blob()
    {
        using var owner = new NativeBlobAssetReference<int>(Bytes(42));
        using (var borrow = owner.Borrow())
        {
            Assert.AreEqual(42, borrow.Value);
            Assert.AreEqual((nint)owner.UnsafePtr, (nint)borrow.UnsafePtr);
            borrow.Value = 7;
        }

        Assert.AreEqual(7, owner.Value);
    }

    [Test]
    public void every_owner_kind_lends_its_root()
    {
        using var native = new NativeBlobAssetReference(Bytes(1));
        using var managed = new ManagedBlobAssetReference(Bytes(2));
        using var managedTyped = new ManagedBlobAssetReference<int>(Bytes(3));
        using (var a = native.Borrow<int>()) Assert.AreEqual(1, a.Value);
        using (var b = managed.Borrow<int>()) Assert.AreEqual(2, b.Value);
        using (var c = managedTyped.Borrow()) Assert.AreEqual(3, c.Value);
    }

    [Test]
    public void borrowing_a_disposed_owner_throws()
    {
        var native = new NativeBlobAssetReference<int>(Bytes(1));
        var managed = new ManagedBlobAssetReference<int>(Bytes(1));
        native.Dispose();
        managed.Dispose();
        Assert.Catch<ObjectDisposedException>(() => native.Borrow().Dispose());
        Assert.Catch<ObjectDisposedException>(() => managed.Borrow().Dispose());
    }

    [Test]
    public void an_ended_borrow_lets_the_owner_dispose()
    {
        var owner = new NativeBlobAssetReference<int>(Bytes(1));
        using (owner.Borrow()) { }
        owner.Dispose();
        Assert.Catch<ObjectDisposedException>(() => _ = owner.Value);
    }

    [Test]
    public void a_default_borrow_disposes_quietly()
    {
        default(BlobBorrow<int>).Dispose();
    }

    [Test]
    public void an_owner_reachable_only_through_a_borrow_survives_collection()
    {
        var borrow = BorrowOfUnreferencedOwner(out var weak);
        try
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.AreEqual(true, weak.IsAlive);
            Assert.AreEqual(99, borrow.Value);
        }
        finally
        {
            borrow.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static BlobBorrow<int> BorrowOfUnreferencedOwner(out WeakReference weak)
    {
        var owner = new NativeBlobAssetReference<int>(Bytes(99));
        weak = new WeakReference(owner);
        return owner.Borrow();
    }

#if DEBUG
    [Test]
    public void disposing_a_borrowed_native_owner_throws_and_keeps_the_blob()
    {
        var owner = new NativeBlobAssetReference<int>(Bytes(5));
        var borrow = owner.Borrow();
        Assert.Catch<InvalidOperationException>(owner.Dispose);
        Assert.AreEqual(5, borrow.Value);
        borrow.Dispose();
        owner.Dispose();
    }

    [Test]
    public void disposing_a_borrowed_managed_owner_throws_and_keeps_it_pinned()
    {
        var owner = new ManagedBlobAssetReference<int>(Bytes(6));
        var borrow = owner.Borrow();
        Assert.Catch<InvalidOperationException>(owner.Dispose);
        Assert.AreEqual(6, owner.Value);
        borrow.Dispose();
        owner.Dispose();
        Assert.Catch<ObjectDisposedException>(() => _ = owner.Value);
    }

    [Test]
    public void disposing_untyped_owners_with_open_borrows_throws()
    {
        using var native = new NativeBlobAssetReference(Bytes(1));
        using var managed = new ManagedBlobAssetReference(Bytes(1));
        var a = native.Borrow<int>();
        var b = managed.Borrow<int>();
        Assert.Catch<InvalidOperationException>(native.Dispose);
        Assert.Catch<InvalidOperationException>(managed.Dispose);
        a.Dispose();
        b.Dispose();
    }

    /// <summary>Disposing a copy as well as the original cannot hide a later open borrow (#441 review).</summary>
    [Test]
    public void disposing_a_borrow_and_its_copy_throws_and_still_guards_the_next_borrow()
    {
        var owner = new NativeBlobAssetReference<int>(Bytes(1));
        var borrow = owner.Borrow();
        var copy = borrow;
        borrow.Dispose();
        var threw = false;
        try { copy.Dispose(); }
        catch (InvalidOperationException) { threw = true; }
        Assert.AreEqual(true, threw);

        var open = owner.Borrow();
        Assert.Catch<InvalidOperationException>(owner.Dispose);
        open.Dispose();
        owner.Dispose();
    }

    [Test]
    public void nested_borrows_all_have_to_end()
    {
        var owner = new NativeBlobAssetReference<int>(Bytes(1));
        var outer = owner.Borrow();
        var inner = owner.Borrow();
        inner.Dispose();
        Assert.Catch<InvalidOperationException>(owner.Dispose);
        outer.Dispose();
        owner.Dispose();
    }
#endif
}
