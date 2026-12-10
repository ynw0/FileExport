#include "GuardCommon.h"

typedef struct _DISK_FILTER {
    PDEVICE_OBJECT LowerDevice;
    IO_REMOVE_LOCK RemoveLock;
    volatile LONG BoundStorage;
} DISK_FILTER, *PDISK_FILTER;

static NTSTATUS
ForwardComplete(_In_ PDEVICE_OBJECT Device, _In_ PIRP Irp, _In_ PVOID Context)
{
    PDISK_FILTER extension = (PDISK_FILTER)Context;
    UNREFERENCED_PARAMETER(Device);
    if (Irp->PendingReturned) {
        IoMarkIrpPending(Irp);
    }
    IoReleaseRemoveLock(&extension->RemoveLock, Irp);
    return STATUS_CONTINUE_COMPLETION;
}

static NTSTATUS
Forward(_In_ PDISK_FILTER Extension, _In_ PIRP Irp)
{
    IoCopyCurrentIrpStackLocationToNext(Irp);
    IoSetCompletionRoutine(Irp, ForwardComplete, Extension, TRUE, TRUE, TRUE);
    if (IoGetCurrentIrpStackLocation(Irp)->MajorFunction == IRP_MJ_POWER) {
        return PoCallDriver(Extension->LowerDevice, Irp);
    }
    return IoCallDriver(Extension->LowerDevice, Irp);
}

static NTSTATUS
Complete(_In_ PIRP Irp, _In_ NTSTATUS Status)
{
    Irp->IoStatus.Status = Status;
    Irp->IoStatus.Information = 0;
    IoCompleteRequest(Irp, IO_NO_INCREMENT);
    return Status;
}

static NTSTATUS
DiskDispatch(_In_ PDEVICE_OBJECT Device, _In_ PIRP Irp)
{
    PDISK_FILTER extension = (PDISK_FILTER)Device->DeviceExtension;
    PIO_STACK_LOCATION stack = IoGetCurrentIrpStackLocation(Irp);
    NTSTATUS status = IoAcquireRemoveLock(&extension->RemoveLock, Irp);

    if (!NT_SUCCESS(status)) {
        return Complete(Irp, status);
    }

    if (stack->MajorFunction == IRP_MJ_PNP) {
        if (stack->MinorFunction == IRP_MN_START_DEVICE) {
            if (IoForwardIrpSynchronously(extension->LowerDevice, Irp)) {
                status = Irp->IoStatus.Status;
                if (NT_SUCCESS(status)) {
                    InterlockedExchange(&extension->BoundStorage, FileExportIsBoundStorage(extension->LowerDevice));
                }
            } else {
                status = STATUS_UNSUCCESSFUL;
            }
            IoReleaseRemoveLock(&extension->RemoveLock, Irp);
            return Complete(Irp, status);
        }
        if (stack->MinorFunction == IRP_MN_REMOVE_DEVICE) {
            PDEVICE_OBJECT lower = extension->LowerDevice;
            IoReleaseRemoveLockAndWait(&extension->RemoveLock, Irp);
            IoSkipCurrentIrpStackLocation(Irp);
            status = IoCallDriver(lower, Irp);
            IoDetachDevice(lower);
            IoDeleteDevice(Device);
            return status;
        }
    }

    // 直接发送到存储设备堆栈的用户请求需要核验服务身份。
    if (InterlockedCompareExchange(&extension->BoundStorage, 0, 0) != 0 &&
        Irp->RequestorMode != KernelMode &&
        stack->MajorFunction != IRP_MJ_CLEANUP && stack->MajorFunction != IRP_MJ_CLOSE &&
        !FileExportIsStationProcess(IoGetRequestorProcess(Irp))) {
        IoReleaseRemoveLock(&extension->RemoveLock, Irp);
        return Complete(Irp, STATUS_ACCESS_DENIED);
    }

    return Forward(extension, Irp);
}

static NTSTATUS
AttachDisk(_In_ PDRIVER_OBJECT Driver, _In_ PDEVICE_OBJECT PhysicalDevice)
{
    PDEVICE_OBJECT filter = NULL;
    PDISK_FILTER extension;
    NTSTATUS status;

    status = IoCreateDevice(Driver, sizeof(DISK_FILTER), NULL, FILE_DEVICE_DISK,
        FILE_DEVICE_SECURE_OPEN, FALSE, &filter);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    extension = (PDISK_FILTER)filter->DeviceExtension;
    IoInitializeRemoveLock(&extension->RemoveLock, 'xEfF', 0, 0);
    status = IoAttachDeviceToDeviceStackSafe(filter, PhysicalDevice, &extension->LowerDevice);
    if (!NT_SUCCESS(status)) {
        IoDeleteDevice(filter);
        return status;
    }

    filter->Flags |= extension->LowerDevice->Flags & (DO_BUFFERED_IO | DO_DIRECT_IO | DO_POWER_PAGABLE);
    filter->DeviceType = extension->LowerDevice->DeviceType;
    filter->Characteristics |= extension->LowerDevice->Characteristics;
    filter->Flags &= ~DO_DEVICE_INITIALIZING;
    return STATUS_SUCCESS;
}

DRIVER_INITIALIZE DriverEntry;

NTSTATUS
DriverEntry(_In_ PDRIVER_OBJECT DriverObject, _In_ PUNICODE_STRING RegistryPath)
{
    ULONG index;
    UNREFERENCED_PARAMETER(RegistryPath);

    for (index = 0; index <= IRP_MJ_MAXIMUM_FUNCTION; ++index) {
        DriverObject->MajorFunction[index] = DiskDispatch;
    }
    DriverObject->DriverExtension->AddDevice = AttachDisk;
    return STATUS_SUCCESS;
}
