#include "GuardCommon.h"
#include <ntddstor.h>

// NT SERVICE\FileExportStation 的服务 SID，按进程主令牌核验。
static const ULONG StationAuthority[] = {
    SECURITY_SERVICE_ID_BASE_RID, 3464775526UL, 3206181585UL, 4169732016UL, 3635568775UL, 1205559512UL
};

BOOLEAN
FileExportIsStationProcess(_In_opt_ PEPROCESS Process)
{
    ULONG sidBytes[SECURITY_MAX_SID_SIZE / sizeof(ULONG)];
    PSID serviceSid = (PSID)sidBytes;
    SID_IDENTIFIER_AUTHORITY ntAuthority = SECURITY_NT_AUTHORITY;
    PACCESS_TOKEN token;
    PTOKEN_USER user = NULL;
    NTSTATUS status;
    BOOLEAN allowed = FALSE;
    UCHAR index;

    if (Process == NULL || KeGetCurrentIrql() != PASSIVE_LEVEL) {
        return FALSE;
    }

    status = RtlInitializeSid(serviceSid, &ntAuthority, RTL_NUMBER_OF(StationAuthority));
    if (!NT_SUCCESS(status)) {
        return FALSE;
    }
    for (index = 0; index < RTL_NUMBER_OF(StationAuthority); ++index) {
        *RtlSubAuthoritySid(serviceSid, index) = StationAuthority[index];
    }

    token = PsReferencePrimaryToken(Process);
    status = SeQueryInformationToken(token, TokenUser, (PVOID *)&user);
    if (NT_SUCCESS(status)) {
        allowed = RtlEqualSid(user->User.Sid, serviceSid);
        ExFreePool(user);
    }
    PsDereferencePrimaryToken(token);
    return allowed;
}

static BOOLEAN
MatchesBoundSerial(_In_reads_bytes_(Length) const UCHAR *Serial, _In_ ULONG Length)
{
    UNICODE_STRING path = RTL_CONSTANT_STRING(L"\\Registry\\Machine\\SOFTWARE\\FileExport\\MediaGuard");
    UNICODE_STRING name = RTL_CONSTANT_STRING(L"BoundSerial");
    OBJECT_ATTRIBUTES attributes;
    union {
        KEY_VALUE_PARTIAL_INFORMATION Value;
        UCHAR Bytes[FIELD_OFFSET(KEY_VALUE_PARTIAL_INFORMATION, Data) + 256 * sizeof(WCHAR)];
    } answer;
    HANDLE key;
    ULONG returned;
    ULONG index;
    NTSTATUS status;
    const WCHAR *configured;

    // 两层过滤器以同一持久化序列号识别绑定盘。按照存储描述符规则去掉两端空格。
    while (Length > 0 && *Serial == ' ') {
        ++Serial;
        --Length;
    }
    while (Length > 0 && Serial[Length - 1] == ' ') {
        --Length;
    }
    if (Length == 0 || Length >= 256) {
        return FALSE;
    }
    InitializeObjectAttributes(&attributes, &path, OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE, NULL, NULL);
    status = ZwOpenKey(&key, KEY_QUERY_VALUE, &attributes);
    if (!NT_SUCCESS(status)) {
        return FALSE;
    }
    status = ZwQueryValueKey(key, &name, KeyValuePartialInformation, &answer, sizeof(answer), &returned);
    ZwClose(key);
    if (!NT_SUCCESS(status) || answer.Value.Type != REG_SZ ||
        answer.Value.DataLength != (Length + 1) * sizeof(WCHAR)) {
        return FALSE;
    }
    configured = (const WCHAR *)answer.Value.Data;
    for (index = 0; index < Length; ++index) {
        if (Serial[index] < 0x20 || Serial[index] > 0x7e || configured[index] != (WCHAR)Serial[index]) {
            return FALSE;
        }
    }
    return configured[Length] == L'\0';
}

BOOLEAN
FileExportIsBoundStorage(_In_ PDEVICE_OBJECT Device)
{
    typedef union _DEVICE_DESCRIPTOR_BUFFER {
        STORAGE_DEVICE_DESCRIPTOR Descriptor;
        UCHAR Bytes[4096];
    } DEVICE_DESCRIPTOR_BUFFER;

    STORAGE_PROPERTY_QUERY query = { StorageDeviceProperty, PropertyStandardQuery, { 0 } };
    DEVICE_DESCRIPTOR_BUFFER answer;
    IO_STATUS_BLOCK ioStatus = { 0 };
    KEVENT completion;
    PIRP irp;
    NTSTATUS status;
    ULONG offset;
    ULONG end;

    if (KeGetCurrentIrql() != PASSIVE_LEVEL) {
        return FALSE;
    }

    KeInitializeEvent(&completion, NotificationEvent, FALSE);
    RtlZeroMemory(&answer, sizeof(answer));
    irp = IoBuildDeviceIoControlRequest(IOCTL_STORAGE_QUERY_PROPERTY, Device, &query, sizeof(query),
        &answer, sizeof(answer), FALSE, &completion, &ioStatus);
    if (irp == NULL) {
        return FALSE;
    }

    status = IoCallDriver(Device, irp);
    if (status == STATUS_PENDING) {
        (VOID)KeWaitForSingleObject(&completion, Executive, KernelMode, FALSE, NULL);
        status = ioStatus.Status;
    }
    if (!NT_SUCCESS(status) || ioStatus.Information < FIELD_OFFSET(STORAGE_DEVICE_DESCRIPTOR, RawDeviceProperties) ||
        ioStatus.Information > sizeof(answer) || answer.Descriptor.BusType != BusTypeUsb) {
        return FALSE;
    }
    offset = answer.Descriptor.SerialNumberOffset;
    if (offset < (ULONG)FIELD_OFFSET(STORAGE_DEVICE_DESCRIPTOR, RawDeviceProperties) || offset >= ioStatus.Information) {
        return FALSE;
    }
    for (end = offset; end < ioStatus.Information; ++end) {
        if (answer.Bytes[end] == '\0') {
            return MatchesBoundSerial(answer.Bytes + offset, end - offset);
        }
    }
    return FALSE;
}
