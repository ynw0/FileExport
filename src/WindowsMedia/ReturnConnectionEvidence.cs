namespace FileExport.WindowsMedia;

internal static class ReturnConnectionEvidence
{
    internal static bool CanConfirm(bool removed, bool changedPort, bool ejected,
        DateTime? ejectionReference, DateTime? arrival, DateTime? removal, DateTime? installation,
        DateTime boot, DateTime now)
    {
        if (removed || changedPort) return true;
        return ejected && ejectionReference is DateTime reference &&
            arrival is DateTime arrived && removal is DateTime left && installation is DateTime installed &&
            reference > boot && reference <= now &&
            left > boot && left < arrived && arrived > reference && arrived <= now &&
            installed <= reference;
    }
}
