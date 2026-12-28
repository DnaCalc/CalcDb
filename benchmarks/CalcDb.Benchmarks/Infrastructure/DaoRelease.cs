using System.Runtime.InteropServices;

namespace CalcDb.Benchmarks.Infrastructure;

public static class DaoRelease
{
    public static void Release<T>(ref T? comObject) where T : class
    {
        T? owned = comObject;
        comObject = null;
        if (owned is not null && Marshal.IsComObject(owned))
        {
            Marshal.FinalReleaseComObject(owned);
        }
    }

    public static void ReleaseOnce<T>(ref T? comObject) where T : class
    {
        T? owned = comObject;
        comObject = null;
        if (owned is not null && Marshal.IsComObject(owned))
        {
            Marshal.ReleaseComObject(owned);
        }
    }

    public static void CloseAndReleaseRecordset(ref Microsoft.Office.Interop.Access.Dao.Recordset? rs)
    {
        Microsoft.Office.Interop.Access.Dao.Recordset? owned = rs;
        rs = null;
        if (owned is null)
        {
            return;
        }
        try
        {
            owned.Close();
        }
        catch
        {
            // Ignore close errors on already-closed or failed cursors during cleanup.
        }
        finally
        {
            if (Marshal.IsComObject(owned))
            {
                Marshal.FinalReleaseComObject(owned);
            }
        }
    }

    public static void CloseAndReleaseDatabase(ref Microsoft.Office.Interop.Access.Dao.Database? db)
    {
        Microsoft.Office.Interop.Access.Dao.Database? owned = db;
        db = null;
        if (owned is null)
        {
            return;
        }
        try
        {
            owned.Close();
        }
        catch
        {
            // Ignore close errors on already-closed handles during cleanup.
        }
        finally
        {
            if (Marshal.IsComObject(owned))
            {
                Marshal.FinalReleaseComObject(owned);
            }
        }
    }
}
