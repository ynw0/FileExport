#pragma warning(push)
#pragma warning(disable: 4324)
#include <fltKernel.h>
#pragma warning(pop)
#include "GuardCommon.h"

static PFLT_FILTER FileExportFilter;

static BOOLEAN
IsBoundVolume(_In_ PFLT_VOLUME Volume)
{
    PDEVICE_OBJECT disk = NULL;
    NTSTATUS status;
    BOOLEAN bound;

    status = FltGetDiskDeviceObject(Volume, &disk);
    if (!NT_SUCCESS(status)) {
        return FALSE;
    }

    bound = FileExportIsBoundStorage(disk);
    ObDereferenceObject(disk);
    return bound;
}

static NTSTATUS
InstanceSetup(
    _In_ PCFLT_RELATED_OBJECTS Objects,
    _In_ FLT_INSTANCE_SETUP_FLAGS Flags,
    _In_ DEVICE_TYPE DeviceType,
    _In_ FLT_FILESYSTEM_TYPE FilesystemType)
{
    UNREFERENCED_PARAMETER(Flags);
    UNREFERENCED_PARAMETER(FilesystemType);

    // 只附加到已绑定 USB 设备的数据卷，保留 Windows 原生存储驱动。
    if (DeviceType != FILE_DEVICE_DISK_FILE_SYSTEM || !IsBoundVolume(Objects->Volume)) {
        return STATUS_FLT_DO_NOT_ATTACH;
    }
    return STATUS_SUCCESS;
}

static FLT_PREOP_CALLBACK_STATUS
EnforceServiceAccess(
    _Inout_ PFLT_CALLBACK_DATA Data,
    _In_ PCFLT_RELATED_OBJECTS Objects,
    _Flt_CompletionContext_Outptr_ PVOID *CompletionContext)
{
    UNREFERENCED_PARAMETER(Objects);
    *CompletionContext = NULL;

    // 允许内核文件系统和缓存管理操作，用户请求只接受输出服务的主令牌。
    if (Data->RequestorMode == KernelMode || FileExportIsStationProcess(FltGetRequestorProcess(Data))) {
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }
    Data->IoStatus.Status = STATUS_ACCESS_DENIED;
    Data->IoStatus.Information = 0;
    return FLT_PREOP_COMPLETE;
}

#define BLOCK_UNAUTHORIZED(Operation) { Operation, 0, EnforceServiceAccess, NULL, NULL }

static const FLT_OPERATION_REGISTRATION Operations[] = {
    BLOCK_UNAUTHORIZED(IRP_MJ_CREATE),
    BLOCK_UNAUTHORIZED(IRP_MJ_READ),
    BLOCK_UNAUTHORIZED(IRP_MJ_WRITE),
    BLOCK_UNAUTHORIZED(IRP_MJ_QUERY_INFORMATION),
    BLOCK_UNAUTHORIZED(IRP_MJ_SET_INFORMATION),
    BLOCK_UNAUTHORIZED(IRP_MJ_DIRECTORY_CONTROL),
    BLOCK_UNAUTHORIZED(IRP_MJ_FILE_SYSTEM_CONTROL),
    { IRP_MJ_OPERATION_END, 0, NULL, NULL, NULL }
};

DRIVER_INITIALIZE DriverEntry;

NTSTATUS
DriverEntry(_In_ PDRIVER_OBJECT DriverObject, _In_ PUNICODE_STRING RegistryPath)
{
    FLT_REGISTRATION registration = { 0 };
    NTSTATUS status;
    UNREFERENCED_PARAMETER(RegistryPath);

    registration.Size = sizeof(registration);
    registration.Version = FLT_REGISTRATION_VERSION;
    registration.OperationRegistration = Operations;
    registration.InstanceSetupCallback = InstanceSetup;
    status = FltRegisterFilter(DriverObject, &registration, &FileExportFilter);
    if (!NT_SUCCESS(status)) {
        return status;
    }
    status = FltStartFiltering(FileExportFilter);
    if (!NT_SUCCESS(status)) {
        FltUnregisterFilter(FileExportFilter);
    }
    return status;
}
