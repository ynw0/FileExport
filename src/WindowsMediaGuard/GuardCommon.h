#pragma once
#include <ntifs.h>

BOOLEAN FileExportIsStationProcess(_In_opt_ PEPROCESS Process);
BOOLEAN FileExportIsBoundStorage(_In_ PDEVICE_OBJECT Device);
