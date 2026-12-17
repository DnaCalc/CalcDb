using System.Runtime.InteropServices;

using CalcDb.Foundation;

namespace CalcDb.Values;

/// <summary>The outcome of one capture: the branch taken, and either the owned value or the typed failure.</summary>
public sealed record CaptureResult(CaptureBranch? Branch, OwnedVariant? Value, CaptureFailure? Failure)
{
    public bool Succeeded => Value is not null;
}

/// <summary>
/// <c>CaptureValueStructural</c> for Windows x64 (II-02 §4, T-INT-38/39/41, FND-COPY/FND-ARRAY-OWN). It produces an
/// independently owned by-value result, choosing its branch by bounded inspection with no foreign call. It records no
/// invented generation counter for caller storage: the caller supplies a valid argument for the call interval, and
/// the ElementwiseCallout branch rereads the live structure after every foreign call instead.
/// </summary>
/// <remarks>
/// No internal latch is held at any point, so the foreign AddRef and Release calls here (and in SafeArrayDestroy on a
/// failure) never run under one. Raw element positions are used only between a source and a destination created with
/// the same shape and element type, so the raw order is the same on both sides.
/// </remarks>
public static unsafe class ValueCapture
{
    private const int MaxElementsInspected = 1 << 20;

    public static CaptureResult Capture(NativeVariant* source, CaptureContract contract, AllocationBudget budget)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(budget);
        if (source is null)
        {
            return Refused(null, CaptureFailureKind.InvalidSource, "A null source VARIANT pointer.");
        }
        var attempt = new Attempt(budget, contract);
        NativeVariant view;
        if (VarTypes.IsByRef(source->Type))
        {
            if (!contract.DereferenceByRef)
            {
                return Refused(null, CaptureFailureKind.InvalidSource, "A ByRef source needs the member's alias path; this contract allows by-value captures only.");
            }
            if (!ByRefVariants.TryDereference(source, out view, out string? why))
            {
                return Refused(null, CaptureFailureKind.InvalidSource, why!);
            }
        }
        else
        {
            view = *source;
        }

        CaptureBranch? branch = Classify(&view, 0, contract, out CaptureFailure? refusal);
        if (branch is null)
        {
            return new CaptureResult(null, null, refusal);
        }

        NativeVariant destination;
        OleAut.VariantInit(&destination);
        bool succeeded = false;
        try
        {
            CaptureFailure? failure = branch switch
            {
                CaptureBranch.NoForeignCode => attempt.CopyNoForeignCode(&view, &destination),
                CaptureBranch.SingleObjectAddRef => attempt.RetainObject(&view, &destination),
                _ => attempt.CopyElementwise(&view, &destination, 0),
            };
            if (failure is not null)
            {
                return new CaptureResult(branch, null, failure with { CompletedElements = attempt.Completed, ForeignRetains = attempt.Retains });
            }
            OwnedVariant owned = OwnedVariant.Adopt(destination);
            succeeded = true;
            return new CaptureResult(branch, owned, null);
        }
        finally
        {
            if (!succeeded)
            {
                if (destination.Vt != (ushort)VarType.Empty)
                {
                    _ = OleAut.VariantClear(&destination);
                }
                attempt.ReleaseReservations();
            }
        }
    }

    private static CaptureResult Refused(CaptureBranch? branch, CaptureFailureKind kind, string detail) => new(branch, null, new CaptureFailure(kind, detail));

    /// <summary>Bounded inspection of the active form, with no foreign call. Null means refused (<paramref name="refusal"/>).</summary>
    private static CaptureBranch? Classify(NativeVariant* v, int depth, CaptureContract contract, out CaptureFailure? refusal)
    {
        refusal = null;
        VarType type = v->Type;
        if (VarTypes.IsByRef(type))
        {
            refusal = new CaptureFailure(CaptureFailureKind.InvalidSource, "A ByRef element inside a by-value capture.");
            return null;
        }
        if (!VarTypes.IsArray(type))
        {
            if (VarTypes.IsPlainScalar(type) || VarTypes.Base(type) == VarType.Bstr)
            {
                return CaptureBranch.NoForeignCode;
            }
            if (VarTypes.IsObject(type))
            {
                return CaptureBranch.SingleObjectAddRef;
            }
            refusal = new CaptureFailure(CaptureFailureKind.UnsupportedCaptureForm, $"{VarTypes.Base(type)} has no safe copy recipe (an opaque record has no retained backing).");
            return null;
        }
        nint psa = v->Pointer;
        VarType element = VarTypes.Base(type);
        if (element is VarType.Empty or VarType.Null)
        {
            refusal = new CaptureFailure(CaptureFailureKind.InvalidSource, $"Invalid SAFEARRAY element type {element}.");
            return null;
        }
        bool isPlainOrBstr = VarTypes.IsPlainScalar(element) || element == VarType.Bstr;
        bool isObject = VarTypes.IsObject(element);
        if (!isPlainOrBstr && !isObject && element != VarType.Variant)
        {
            refusal = new CaptureFailure(CaptureFailureKind.UnsupportedCaptureForm, $"An array of {element} has no safe copy recipe.");
            return null;
        }
        if (psa == 0)
        {
            return CaptureBranch.NoForeignCode;
        }
        if (!SafeArrays.TryValidateDescriptor(psa, element, out (int Lower, int Count)[] shape, out _, out int shapeHr, out string? shapeFailure))
        {
            refusal = shapeHr is OleAut.DISP_E_OVERFLOW or OleAut.E_INVALIDARG or OleAut.DISP_E_BADVARTYPE
                ? new CaptureFailure(CaptureFailureKind.InvalidSource, shapeFailure ?? "Invalid SAFEARRAY descriptor.")
                : new CaptureFailure(CaptureFailureKind.PlatformFailure, shapeFailure ?? "SafeArray metadata query failed during inspection.") { HResult = shapeHr };
            return null;
        }
        if (isPlainOrBstr)
        {
            return CaptureBranch.NoForeignCode;
        }
        if (isObject)
        {
            return CaptureBranch.ElementwiseCallout;
        }
        if (depth >= contract.MaxNesting)
        {
            refusal = new CaptureFailure(CaptureFailureKind.UnsupportedCaptureForm, $"Nested arrays deeper than {contract.MaxNesting}.");
            return null;
        }
        long count;
        try
        {
            count = SafeArrays.ElementCount(shape);
        }
        catch (OverflowException)
        {
            refusal = new CaptureFailure(CaptureFailureKind.InvalidSource, "Array size overflows.");
            return null;
        }
        if (count > MaxElementsInspected)
        {
            refusal = new CaptureFailure(CaptureFailureKind.UnsupportedCaptureForm, $"{count} elements exceed the inspection bound.");
            return null;
        }
        void* data = null;
        int accessHr = OleAut.SafeArrayAccessData(psa, &data);
        if (accessHr != OleAut.S_OK)
        {
            refusal = new CaptureFailure(CaptureFailureKind.PlatformFailure, "SafeArrayAccessData failed during inspection.") { HResult = accessHr };
            return null;
        }
        try
        {
            if (count > 0 && data is null)
            {
                refusal = new CaptureFailure(CaptureFailureKind.InvalidSource, "SafeArrayAccessData returned a null data pointer.");
                return null;
            }
            CaptureBranch result = CaptureBranch.NoForeignCode;
            for (long i = 0; i < count; i++)
            {
                CaptureBranch? inner = Classify((NativeVariant*)data + i, depth + 1, contract, out refusal);
                if (inner is null)
                {
                    return null;
                }
                if (inner != CaptureBranch.NoForeignCode)
                {
                    result = CaptureBranch.ElementwiseCallout;
                }
            }
            return result;
        }
        finally
        {
            _ = OleAut.SafeArrayUnaccessData(psa);
        }
    }

    /// <summary>One capture attempt: its reservations, completed prefix and foreign effects (II-02 §4, CopyAttempt).</summary>
    private sealed class Attempt(AllocationBudget budget, CaptureContract contract)
    {
        private long _reserved;

        public int Completed { get; private set; }

        public int Retains { get; private set; }

        private bool Reserve(long bytes)
        {
            if (!budget.TryReserve(bytes))
            {
                return false;
            }
            _reserved += bytes;
            return true;
        }

        public void ReleaseReservations()
        {
            budget.Release(_reserved);
            _reserved = 0;
        }

        /// <summary>A complete copy on the calling thread; no foreign code runs, so the valid argument is stable throughout.</summary>
        public CaptureFailure? CopyNoForeignCode(NativeVariant* source, NativeVariant* destination)
        {
            VarType type = source->Type;
            if (!VarTypes.IsArray(type))
            {
                if (VarTypes.Base(type) != VarType.Bstr)
                {
                    *destination = *source;
                    return null;
                }
                CaptureFailure? copied = CopyBstr(source->Pointer, &destination->Pointer);
                if (copied is null)
                {
                    destination->Vt = (ushort)VarType.Bstr;
                }
                return copied;
            }
            nint psa = source->Pointer;
            if (psa == 0)
            {
                *destination = *source;
                return null;
            }
            VarType element = VarTypes.Base(type);
            if (!SafeArrays.TryValidateDescriptor(psa, element, out (int Lower, int Count)[] shape, out uint elementSize, out int shapeHr, out string? shapeFailure))
            {
                return shapeHr is OleAut.DISP_E_OVERFLOW or OleAut.E_INVALIDARG or OleAut.DISP_E_BADVARTYPE
                    ? new CaptureFailure(CaptureFailureKind.InvalidSource, shapeFailure ?? "Invalid SAFEARRAY descriptor.")
                    : new CaptureFailure(CaptureFailureKind.PlatformFailure, shapeFailure ?? "SafeArray metadata query failed.") { HResult = shapeHr };
            }
            long count;
            long bytes;
            try
            {
                count = SafeArrays.ElementCount(shape);
                bytes = checked((count * elementSize) + 24 + (8L * shape.Length));
            }
            catch (OverflowException)
            {
                return new CaptureFailure(CaptureFailureKind.InvalidSource, "Array size overflows.");
            }
            if (!Reserve(bytes))
            {
                return new CaptureFailure(CaptureFailureKind.BudgetExhausted, $"Array copy needs {bytes} bytes; {budget.Remaining} remain.");
            }
            nint copy;
            try
            {
                copy = SafeArrays.Create(element, shape);
            }
            catch (ArgumentException ex)
            {
                return new CaptureFailure(CaptureFailureKind.InvalidSource, ex.Message);
            }
            catch (AutomationServiceException ex)
            {
                return new CaptureFailure(CaptureFailureKind.AllocationFailed, "SafeArrayCreate failed.") { HResult = ex.HResult };
            }
            void* from = null;
            void* to = null;
            bool accessedFrom = false;
            bool accessedTo = false;
            bool committed = false;
            CaptureFailure? failure = null;
            try
            {
                uint copyElementSize = OleAut.SafeArrayGetElemsize(copy);
                if (copyElementSize != elementSize)
                {
                    return new CaptureFailure(
                        CaptureFailureKind.InvalidSource,
                        $"Source SAFEARRAY element size {elementSize} does not match destination element size {copyElementSize} for {element}.");
                }
                int hrFrom = OleAut.SafeArrayAccessData(psa, &from);
                if (hrFrom != OleAut.S_OK)
                {
                    return new CaptureFailure(CaptureFailureKind.PlatformFailure, "SafeArrayAccessData failed on source array.") { HResult = hrFrom };
                }
                accessedFrom = true;
                int hrTo = OleAut.SafeArrayAccessData(copy, &to);
                if (hrTo != OleAut.S_OK)
                {
                    return new CaptureFailure(CaptureFailureKind.PlatformFailure, "SafeArrayAccessData failed on destination array.") { HResult = hrTo };
                }
                accessedTo = true;
                if (count > 0)
                {
                    if (from is null || to is null)
                    {
                        return new CaptureFailure(CaptureFailureKind.InvalidSource, "SafeArrayAccessData returned a null data pointer.");
                    }
                    if (VarTypes.IsPlainScalar(element))
                    {
                        long copyBytes;
                        try
                        {
                            copyBytes = checked(count * copyElementSize);
                        }
                        catch (OverflowException)
                        {
                            return new CaptureFailure(CaptureFailureKind.InvalidSource, "Array size overflows.");
                        }
                        Buffer.MemoryCopy(from, to, copyBytes, copyBytes);
                    }
                    else if (element == VarType.Bstr)
                    {
                        for (long i = 0; i < count && failure is null; i++)
                        {
                            failure = CopyBstr(((nint*)from)[i], (nint*)to + i);
                        }
                    }
                    else
                    {
                        for (long i = 0; i < count && failure is null; i++)
                        {
                            failure = CopyNoForeignCode((NativeVariant*)from + i, (NativeVariant*)to + i);
                        }
                    }
                }
                if (failure is not null)
                {
                    return failure;
                }
                destination->Pointer = copy;
                destination->Vt = (ushort)type;
                committed = true;
                return null;
            }
            finally
            {
                if (accessedTo)
                {
                    _ = OleAut.SafeArrayUnaccessData(copy);
                }
                if (accessedFrom)
                {
                    _ = OleAut.SafeArrayUnaccessData(psa);
                }
                if (!committed)
                {
                    _ = OleAut.SafeArrayDestroy(copy);
                }
            }
        }

        private CaptureFailure? CopyBstr(nint bstr, nint* slot)
        {
            if (bstr == 0)
            {
                *slot = 0;
                return null;
            }
            uint length = OleAut.SysStringByteLen(bstr);
            if (!Reserve(length + 6L))
            {
                return new CaptureFailure(CaptureFailureKind.BudgetExhausted, $"BSTR of {length} bytes exceeds the budget.");
            }
            nint copy = OleAut.SysAllocStringByteLen((byte*)bstr, length);
            if (copy == 0)
            {
                return new CaptureFailure(CaptureFailureKind.AllocationFailed, "SysAllocStringByteLen failed.");
            }
            *slot = copy;
            return null;
        }

        /// <summary>Read the one interface pointer into the attempt and retain it once; the source slot is not reread.</summary>
        public CaptureFailure? RetainObject(NativeVariant* source, NativeVariant* destination)
        {
            nint unknown = source->Pointer;
            if (unknown != 0)
            {
                _ = OleAut.AddRef(unknown);
                Retains++;
            }
            destination->Pointer = unknown;
            destination->Vt = source->Vt;
            return null;
        }

        /// <summary>
        /// Element by element under the source's retained backing (SafeArrayLock): before each element the live
        /// dimensions, bounds and element size are reread; each element is read fresh; a foreign AddRef may run
        /// between elements. A changed structure stops the attempt with its prefix accounted; it never restarts.
        /// </summary>
        public CaptureFailure? CopyElementwise(NativeVariant* source, NativeVariant* destination, int depth)
        {
            nint psa = source->Pointer;
            VarType type = source->Type;
            VarType element = VarTypes.Base(type);
            int hr = OleAut.SafeArrayLock(psa);
            if (hr != OleAut.S_OK)
            {
                return new CaptureFailure(CaptureFailureKind.PlatformFailure, "SafeArrayLock failed.") { HResult = hr };
            }
            nint copy = 0;
            void* to = null;
            bool accessedTo = false;
            bool committed = false;
            CaptureFailure? failure = null;
            try
            {
                if (!SafeArrays.TryValidateDescriptor(psa, element, out (int Lower, int Count)[] shape, out uint elementSize, out int shapeHr, out string? shapeFailure))
                {
                    return failure = shapeHr is OleAut.DISP_E_OVERFLOW or OleAut.E_INVALIDARG or OleAut.DISP_E_BADVARTYPE
                        ? new CaptureFailure(CaptureFailureKind.InvalidSource, shapeFailure ?? "Invalid SAFEARRAY descriptor.")
                        : new CaptureFailure(CaptureFailureKind.PlatformFailure, shapeFailure ?? "SafeArray metadata query failed.") { HResult = shapeHr };
                }
                long count;
                long bytes;
                try
                {
                    count = SafeArrays.ElementCount(shape);
                    bytes = checked((count * elementSize) + 24 + (8L * shape.Length));
                }
                catch (OverflowException)
                {
                    return failure = new CaptureFailure(CaptureFailureKind.InvalidSource, "Array size overflows.");
                }
                if (!Reserve(bytes))
                {
                    return failure = new CaptureFailure(CaptureFailureKind.BudgetExhausted, "Array copy exceeds the budget.");
                }
                try
                {
                    copy = SafeArrays.Create(element, shape);
                }
                catch (ArgumentException ex)
                {
                    return failure = new CaptureFailure(CaptureFailureKind.InvalidSource, ex.Message);
                }
                catch (AutomationServiceException ex)
                {
                    return failure = new CaptureFailure(CaptureFailureKind.AllocationFailed, "SafeArrayCreate failed.") { HResult = ex.HResult };
                }
                uint copyElementSize = OleAut.SafeArrayGetElemsize(copy);
                if (copyElementSize != elementSize)
                {
                    return failure = new CaptureFailure(
                        CaptureFailureKind.InvalidSource,
                        $"Source SAFEARRAY element size {elementSize} does not match destination element size {copyElementSize} for {element}.");
                }
                int hrTo = OleAut.SafeArrayAccessData(copy, &to);
                if (hrTo != OleAut.S_OK)
                {
                    return failure = new CaptureFailure(CaptureFailureKind.PlatformFailure, "SafeArrayAccessData failed on destination array.") { HResult = hrTo };
                }
                accessedTo = true;
                if (count > 0 && to is null)
                {
                    return failure = new CaptureFailure(CaptureFailureKind.InvalidSource, "SafeArrayAccessData returned a null destination pointer.");
                }
                for (long i = 0; i < count; i++)
                {
                    if (!SameStructure(psa, shape, elementSize, element))
                    {
                        return failure = new CaptureFailure(CaptureFailureKind.StructureChanged, $"The source array's structure changed before element {i}.");
                    }
                    // The lock keeps the data block in place; the element itself is read now, not from an earlier pass.
                    byte* data = (byte*)*(nint*)((byte*)psa + TargetDeclarations.WindowsX64.SafeArray.DataOffset);
                    if (data is null)
                    {
                        return failure = new CaptureFailure(CaptureFailureKind.InvalidSource, "SAFEARRAY has a null data pointer.");
                    }
                    if (VarTypes.IsObject(element))
                    {
                        nint unknown = *(nint*)(data + (i * elementSize));
                        if (unknown != 0)
                        {
                            _ = OleAut.AddRef(unknown);
                            Retains++;
                        }
                        ((nint*)to)[i] = unknown;
                    }
                    else
                    {
                        NativeVariant* item = (NativeVariant*)(data + (i * elementSize));
                        NativeVariant snapshot = *item;
                        CaptureBranch? branch = Classify(&snapshot, depth + 1, contract, out CaptureFailure? refusal);
                        if (branch is null)
                        {
                            return failure = refusal;
                        }
                        NativeVariant* target = (NativeVariant*)to + i;
                        failure = branch switch
                        {
                            CaptureBranch.NoForeignCode => CopyNoForeignCode(&snapshot, target),
                            CaptureBranch.SingleObjectAddRef => RetainObject(&snapshot, target),
                            _ => CopyElementwise(&snapshot, target, depth + 1),
                        };
                        if (failure is not null)
                        {
                            return failure;
                        }
                    }
                    Completed++;
                }
                destination->Pointer = copy;
                destination->Vt = (ushort)type;
                committed = true;
                return null;
            }
            finally
            {
                if (copy != 0)
                {
                    if (accessedTo)
                    {
                        _ = OleAut.SafeArrayUnaccessData(copy);
                    }
                    if (!committed)
                    {
                        // Releases every element already captured: each retain is balanced once, outside any latch.
                        _ = OleAut.SafeArrayDestroy(copy);
                    }
                }
                _ = OleAut.SafeArrayUnlock(psa);
            }
        }

        private static bool SameStructure(nint psa, (int Lower, int Count)[] shape, uint elementSize, VarType element)
        {
            if (OleAut.SafeArrayGetDim(psa) != shape.Length
                || OleAut.SafeArrayGetElemsize(psa) != elementSize
                || !SafeArrays.TryValidateVartype(psa, element, out _, out _))
            {
                return false;
            }
            return SafeArrays.TryGetShape(psa, out (int Lower, int Count)[] now, out _, out _)
                && now.AsSpan().SequenceEqual(shape);
        }
    }
}
