/*
 * Copyright (c) Alexandre Mutel. All rights reserved.
 * Licensed under the BSD-Clause 2 license.
 * See license.txt file in the project root for full license information.
 *
 * Freestanding UEFI chainloader for XenoAtom.Melody (x86_64 & aarch64).
 *
 * The disk has two copies of the system, A and B. On the ESP:
 *
 *   /melody/default       its first letter names the copy that starts, A or B
 *   /melody/machine.cfg   optional: cmdline=, what belongs to this machine
 *   /melody/<a|b>/boot.cfg  kernel=, initrd=, cmdline=. Without it the copy does not exist.
 *
 * A firmware variable can order one start of the other copy. It is deleted before that
 * copy starts, so any reset, for any reason, brings the default back.
 *
 * The initramfs is exposed via Linux's EFI_LOAD_FILE2_PROTOCOL (LINUX_EFI_INITRD_MEDIA_GUID),
 * and the CONFIG_EFI_STUB kernel is launched via BS->LoadImage + BS->StartImage.
 *
 * An update never replaces this program, so it is the one part without a second copy.
 */

#include <stddef.h>
#include <stdint.h>

#if defined(__x86_64__)
#define EFIAPI __attribute__((ms_abi))
#elif defined(__aarch64__)
#define EFIAPI /* AAPCS64 */
#else
#error "Unsupported UEFI architecture"
#endif

typedef uint64_t EFI_STATUS;
typedef uint64_t UINTN;
typedef uint16_t CHAR16;
typedef uint8_t BOOLEAN;
typedef void *EFI_HANDLE;

#define EFI_SUCCESS               0ULL
#define EFI_ERROR_BIT             (1ULL << 63)
#define EFI_IS_ERROR(s)           (((s) & EFI_ERROR_BIT) != 0)
#define EFI_INVALID_PARAMETER     (EFI_ERROR_BIT | 2ULL)
#define EFI_UNSUPPORTED           (EFI_ERROR_BIT | 3ULL)
#define EFI_BUFFER_TOO_SMALL      (EFI_ERROR_BIT | 5ULL)
#define EFI_NOT_FOUND             (EFI_ERROR_BIT | 14ULL)
#define EFI_LOAD_ERROR            (EFI_ERROR_BIT | 1ULL)

#define EFI_LOADER_DATA           2U
#define EFI_NATIVE_INTERFACE      0U
#define EFI_FILE_MODE_READ        0x0000000000000001ULL

/* A start that hangs before the kernel takes over ends with a reset. Each copy gets the whole time,
 * because the kernel before it can have used it, or stopped the timer. ExitBootServices stops it.
 * Codes up to 0xFFFF belong to the firmware. */
#define START_TIMEOUT_SECONDS     300U
#define START_TIMEOUT_CODE        0x10000ULL

#define MAX_CONFIG_BYTES          16384U
#define MAX_PATH_CHARS            256U
#define MAX_CMDLINE_CHARS         2048U
/* boot.cfg and machine.cfg together leave room for what start_copy adds with the longest reason, so
 * whether a copy starts never depends on the reason. SystemDiskLayout.MaxCommandLineLength is one less. */
#define MAX_CONFIG_CMDLINE_CHARS  (MAX_CMDLINE_CHARS + 1U - \
    sizeof(" melody.esp=00000000-0000-0000-0000-000000000000 melody.copy=A,fallback"))
#define MAX_KERNEL_BYTES          (128ULL * 1024ULL * 1024ULL)
#define MAX_INITRD_BYTES          (256ULL * 1024ULL * 1024ULL)

typedef struct {
    uint32_t Data1;
    uint16_t Data2;
    uint16_t Data3;
    uint8_t  Data4[8];
} EFI_GUID;

typedef struct {
    uint64_t Signature;
    uint32_t Revision;
    uint32_t HeaderSize;
    uint32_t CRC32;
    uint32_t Reserved;
} EFI_TABLE_HEADER;

typedef struct {
    uint8_t  Type;
    uint8_t  SubType;
    uint16_t Length;
} __attribute__((packed)) EFI_DEVICE_PATH_PROTOCOL;

typedef struct {
    EFI_DEVICE_PATH_PROTOCOL Header;
    EFI_GUID                 Guid;
} __attribute__((packed)) VENDOR_DEVICE_PATH;

typedef struct {
    VENDOR_DEVICE_PATH       Vendor;
    EFI_DEVICE_PATH_PROTOCOL End;
} __attribute__((packed)) LINUX_INITRD_DEVICE_PATH;

typedef struct {
    EFI_DEVICE_PATH_PROTOCOL Header;
    uint32_t                 PartitionNumber;
    uint64_t                 PartitionStart;
    uint64_t                 PartitionSize;
    uint8_t                  Signature[16]; /* the GUID of the partition */
    uint8_t                  PartitionFormat;
    uint8_t                  SignatureType; /* 2: a GUID */
} __attribute__((packed)) HARDDRIVE_DEVICE_PATH;

typedef struct EFI_SIMPLE_TEXT_OUTPUT_PROTOCOL EFI_SIMPLE_TEXT_OUTPUT_PROTOCOL;
struct EFI_SIMPLE_TEXT_OUTPUT_PROTOCOL {
    EFI_STATUS (EFIAPI *Reset)(EFI_SIMPLE_TEXT_OUTPUT_PROTOCOL *This, BOOLEAN ExtendedVerification);
    EFI_STATUS (EFIAPI *OutputString)(EFI_SIMPLE_TEXT_OUTPUT_PROTOCOL *This, const CHAR16 *String);
};

typedef struct EFI_BOOT_SERVICES EFI_BOOT_SERVICES;
struct EFI_BOOT_SERVICES {
    EFI_TABLE_HEADER Hdr;

    /* Task Priority Services */
    void *RaiseTPL;
    void *RestoreTPL;

    /* Memory Services */
    void *AllocatePages;
    void *FreePages;
    void *GetMemoryMap;
    EFI_STATUS (EFIAPI *AllocatePool)(uint32_t PoolType, UINTN Size, void **Buffer);
    EFI_STATUS (EFIAPI *FreePool)(void *Buffer);

    /* Event & Timer Services */
    void *CreateEvent;
    void *SetTimer;
    void *WaitForEvent;
    void *SignalEvent;
    void *CloseEvent;
    void *CheckEvent;

    /* Protocol Handler Services */
    EFI_STATUS (EFIAPI *InstallProtocolInterface)(
        EFI_HANDLE *Handle,
        const EFI_GUID *Protocol,
        uint32_t InterfaceType,
        void *Interface);
    void *ReinstallProtocolInterface;
    EFI_STATUS (EFIAPI *UninstallProtocolInterface)(
        EFI_HANDLE Handle,
        const EFI_GUID *Protocol,
        void *Interface);
    EFI_STATUS (EFIAPI *HandleProtocol)(
        EFI_HANDLE Handle,
        const EFI_GUID *Protocol,
        void **Interface);
    void *Reserved;
    void *RegisterProtocolNotify;
    void *LocateHandle;
    void *LocateDevicePath;
    void *InstallConfigurationTable;

    /* Image Services */
    EFI_STATUS (EFIAPI *LoadImage)(
        BOOLEAN BootPolicy,
        EFI_HANDLE ParentImageHandle,
        EFI_DEVICE_PATH_PROTOCOL *DevicePath,
        void *SourceBuffer,
        UINTN SourceSize,
        EFI_HANDLE *ImageHandle);
    EFI_STATUS (EFIAPI *StartImage)(
        EFI_HANDLE ImageHandle,
        UINTN *ExitDataSize,
        CHAR16 **ExitData);
    void *Exit;
    EFI_STATUS (EFIAPI *UnloadImage)(EFI_HANDLE ImageHandle);
    void *ExitBootServices;

    /* Miscellaneous Services */
    void *GetNextMonotonicCount;
    EFI_STATUS (EFIAPI *Stall)(UINTN Microseconds);
    EFI_STATUS (EFIAPI *SetWatchdogTimer)(
        UINTN Timeout,
        uint64_t WatchdogCode,
        UINTN DataSize,
        CHAR16 *WatchdogData);
};

typedef struct {
    EFI_TABLE_HEADER Hdr;

    /* Time Services */
    void *GetTime;
    void *SetTime;
    void *GetWakeupTime;
    void *SetWakeupTime;

    /* Virtual Memory Services */
    void *SetVirtualAddressMap;
    void *ConvertPointer;

    /* Variable Services */
    EFI_STATUS (EFIAPI *GetVariable)(
        const CHAR16 *VariableName,
        const EFI_GUID *VendorGuid,
        uint32_t *Attributes,
        UINTN *DataSize,
        void *Data);
    void *GetNextVariableName;
    EFI_STATUS (EFIAPI *SetVariable)(
        const CHAR16 *VariableName,
        const EFI_GUID *VendorGuid,
        uint32_t Attributes,
        UINTN DataSize,
        const void *Data);
} EFI_RUNTIME_SERVICES;

typedef struct {
    EFI_TABLE_HEADER                 Hdr;
    CHAR16                          *FirmwareVendor;
    uint32_t                         FirmwareRevision;
    EFI_HANDLE                       ConsoleInHandle;
    void                            *ConIn;
    EFI_HANDLE                       ConsoleOutHandle;
    EFI_SIMPLE_TEXT_OUTPUT_PROTOCOL *ConOut;
    EFI_HANDLE                       StandardErrorHandle;
    EFI_SIMPLE_TEXT_OUTPUT_PROTOCOL *StdErr;
    EFI_RUNTIME_SERVICES            *RuntimeServices;
    EFI_BOOT_SERVICES               *BootServices;
    UINTN                            NumberOfTableEntries;
    void                            *ConfigurationTable;
} EFI_SYSTEM_TABLE;

typedef struct {
    uint32_t                  Revision;
    EFI_HANDLE                ParentHandle;
    EFI_SYSTEM_TABLE         *SystemTable;
    EFI_HANDLE                DeviceHandle;
    EFI_DEVICE_PATH_PROTOCOL *FilePath;
    void                     *Reserved;
    uint32_t                  LoadOptionsSize;
    void                     *LoadOptions;
    void                     *ImageBase;
    uint64_t                  ImageSize;
    uint32_t                  ImageCodeType;
    uint32_t                  ImageDataType;
    void                     *Unload;
} EFI_LOADED_IMAGE_PROTOCOL;

typedef struct EFI_FILE_PROTOCOL EFI_FILE_PROTOCOL;
struct EFI_FILE_PROTOCOL {
    uint64_t Revision;
    EFI_STATUS (EFIAPI *Open)(
        EFI_FILE_PROTOCOL *This,
        EFI_FILE_PROTOCOL **NewHandle,
        const CHAR16 *FileName,
        uint64_t OpenMode,
        uint64_t Attributes);
    EFI_STATUS (EFIAPI *Close)(EFI_FILE_PROTOCOL *This);
    void *Delete;
    EFI_STATUS (EFIAPI *Read)(
        EFI_FILE_PROTOCOL *This,
        UINTN *BufferSize,
        void *Buffer);
    void *Write;
    void *GetPosition;
    void *SetPosition;
    EFI_STATUS (EFIAPI *GetInfo)(
        EFI_FILE_PROTOCOL *This,
        const EFI_GUID *InformationType,
        UINTN *BufferSize,
        void *Buffer);
};

typedef struct {
    uint64_t Size;
    uint64_t FileSize;
    uint64_t PhysicalSize;
    uint8_t  CreateTime[16];
    uint8_t  LastAccessTime[16];
    uint8_t  ModificationTime[16];
    uint64_t Attribute;
    CHAR16   FileName[1];
} EFI_FILE_INFO;

typedef struct EFI_SIMPLE_FILE_SYSTEM_PROTOCOL EFI_SIMPLE_FILE_SYSTEM_PROTOCOL;
struct EFI_SIMPLE_FILE_SYSTEM_PROTOCOL {
    uint64_t Revision;
    EFI_STATUS (EFIAPI *OpenVolume)(
        EFI_SIMPLE_FILE_SYSTEM_PROTOCOL *This,
        EFI_FILE_PROTOCOL **Root);
};

typedef struct EFI_LOAD_FILE2_PROTOCOL EFI_LOAD_FILE2_PROTOCOL;
struct EFI_LOAD_FILE2_PROTOCOL {
    EFI_STATUS (EFIAPI *LoadFile)(
        EFI_LOAD_FILE2_PROTOCOL *This,
        EFI_DEVICE_PATH_PROTOCOL *FilePath,
        BOOLEAN BootPolicy,
        UINTN *BufferSize,
        void *Buffer);
};

/* The declarations above intentionally stop after the last service we use. Check the
 * UEFI 2.10 64-bit ABI on both targets, including the flexible FILE_INFO name. */
_Static_assert(sizeof(void *) == 8 && sizeof(L""[0]) == 2, "64-bit UEFI with short wchar required");
_Static_assert(sizeof(EFI_GUID) == 16 && sizeof(LINUX_INITRD_DEVICE_PATH) == 24, "device path ABI");
_Static_assert(sizeof(HARDDRIVE_DEVICE_PATH) == 42, "hard drive path ABI");
_Static_assert(offsetof(EFI_SYSTEM_TABLE, RuntimeServices) == 88 &&
               offsetof(EFI_SYSTEM_TABLE, BootServices) == 96, "system table ABI");
_Static_assert(offsetof(EFI_RUNTIME_SERVICES, GetVariable) == 72 &&
               offsetof(EFI_RUNTIME_SERVICES, SetVariable) == 88, "variable ABI");
_Static_assert(offsetof(EFI_BOOT_SERVICES, AllocatePool) == 64, "pool ABI");
_Static_assert(offsetof(EFI_BOOT_SERVICES, HandleProtocol) == 152, "protocol ABI");
_Static_assert(offsetof(EFI_BOOT_SERVICES, LoadImage) == 200, "image ABI");
_Static_assert(offsetof(EFI_BOOT_SERVICES, SetWatchdogTimer) == 256, "watchdog ABI");
_Static_assert(offsetof(EFI_LOADED_IMAGE_PROTOCOL, DeviceHandle) == 24 &&
               offsetof(EFI_LOADED_IMAGE_PROTOCOL, LoadOptions) == 56, "loaded image ABI");
_Static_assert(offsetof(EFI_FILE_PROTOCOL, GetInfo) == 64 && offsetof(EFI_FILE_INFO, FileName) == 80, "file ABI");

static const EFI_GUID gEfiLoadedImageProtocolGuid = {
    0x5B1B31A1U, 0x9562U, 0x11D2U, { 0x8EU, 0x3FU, 0x00U, 0xA0U, 0xC9U, 0x69U, 0x72U, 0x3BU }
};

static const EFI_GUID gEfiDevicePathProtocolGuid = {
    0x09576E91U, 0x6D3FU, 0x11D2U, { 0x8EU, 0x39U, 0x00U, 0xA0U, 0xC9U, 0x69U, 0x72U, 0x3BU }
};

static const EFI_GUID gEfiSimpleFileSystemProtocolGuid = {
    0x964E5B22U, 0x6459U, 0x11D2U, { 0x8EU, 0x39U, 0x00U, 0xA0U, 0xC9U, 0x69U, 0x72U, 0x3BU }
};

static const EFI_GUID gEfiFileInfoGuid = {
    0x09576E92U, 0x6D3FU, 0x11D2U, { 0x8EU, 0x39U, 0x00U, 0xA0U, 0xC9U, 0x69U, 0x72U, 0x3BU }
};

static const EFI_GUID gEfiLoadFile2ProtocolGuid = {
    0x4006C0C1U, 0xFCB3U, 0x403EU, { 0x99U, 0x6DU, 0x4AU, 0x6CU, 0x87U, 0x24U, 0xE0U, 0x6DU }
};

/* The order to start one copy once: its letter, then the GUID of the partition of its ESP. */
static const CHAR16 gBootOnceName[] = L"MelodyBootOnce";
static const EFI_GUID gBootOnceVendorGuid = {
    0x6D656C6FU, 0x6479U, 0x4F53U, { 0x9BU, 0x1EU, 0x5AU, 0x2CU, 0x7EU, 0x8FU, 0x9AU, 0x01U }
};

static const LINUX_INITRD_DEVICE_PATH gLinuxInitrdDevicePath = {
    .Vendor = {
        .Header = { 0x04U, 0x03U, (uint16_t)sizeof(VENDOR_DEVICE_PATH) },
        .Guid = { 0x5568E427U, 0x68FCU, 0x4F3DU, { 0xACU, 0x74U, 0xCAU, 0x55U, 0x52U, 0x31U, 0xCCU, 0x68U } }
    },
    .End = { 0x7FU, 0xFFU, (uint16_t)sizeof(EFI_DEVICE_PATH_PROTOCOL) }
};

typedef struct {
    EFI_LOAD_FILE2_PROTOCOL Protocol;
    const uint8_t          *Data;
    UINTN                   Size;
} MELODY_INITRD_LOADER;

typedef struct {
    CHAR16 KernelPath[MAX_PATH_CHARS];
    CHAR16 InitrdPath[MAX_PATH_CHARS];
    CHAR16 Cmdline[MAX_CMDLINE_CHARS];
} MELODY_BOOT_CONFIG;

typedef struct {
    EFI_HANDLE                      Image;
    EFI_SYSTEM_TABLE               *SystemTable;
    EFI_FILE_PROTOCOL              *Root;
    const EFI_DEVICE_PATH_PROTOCOL *EspPath;
    size_t                          EspPathLength; /* without its end node */
    uint8_t                         EspGuid[16];
} MELODY_LOADER;

void *memcpy(void *dst, const void *src, size_t n) {
    uint8_t *d = (uint8_t *)dst;
    const uint8_t *s = (const uint8_t *)src;
    for (size_t i = 0; i < n; i++) {
        d[i] = s[i];
    }
    return dst;
}

void *memset(void *dst, int c, size_t n) {
    uint8_t *d = (uint8_t *)dst;
    uint8_t b = (uint8_t)c;
    for (size_t i = 0; i < n; i++) {
        d[i] = b;
    }
    return dst;
}

static void print_ascii(EFI_SYSTEM_TABLE *st, const char *s) {
    if (!st || !st->ConOut || !st->ConOut->OutputString || !s) {
        return;
    }
    CHAR16 buf[128];
    size_t idx = 0;
    while (*s) {
        if (*s == '\n') {
            if (idx >= 125) {
                buf[idx] = 0;
                st->ConOut->OutputString(st->ConOut, buf);
                idx = 0;
            }
            buf[idx++] = L'\r';
            buf[idx++] = L'\n';
        } else {
            if (idx >= 126) {
                buf[idx] = 0;
                st->ConOut->OutputString(st->ConOut, buf);
                idx = 0;
            }
            buf[idx++] = (CHAR16)(uint8_t)(*s);
        }
        s++;
    }
    if (idx > 0) {
        buf[idx] = 0;
        st->ConOut->OutputString(st->ConOut, buf);
    }
}

static void print_hex64(EFI_SYSTEM_TABLE *st, uint64_t val) {
    static const char hex[] = "0123456789ABCDEF";
    char out[19];
    out[0] = '0';
    out[1] = 'x';
    for (int i = 0; i < 16; i++) {
        out[2 + i] = hex[(val >> ((15 - i) * 4)) & 0xFU];
    }
    out[18] = '\0';
    print_ascii(st, out);
}

static void print_error(EFI_SYSTEM_TABLE *st, const char *message, EFI_STATUS status) {
    print_ascii(st, "[melody_boot] ");
    print_ascii(st, message);
    print_ascii(st, ": ");
    print_hex64(st, status);
    print_ascii(st, "\n");
}

static size_t str16_len(const CHAR16 *s) {
    size_t n = 0;
    while (s[n] != 0) {
        n++;
    }
    return n;
}

static int ascii_eq_n(const char *a, size_t alen, const char *lit) {
    size_t i = 0;
    while (i < alen && lit[i] != '\0') {
        if (a[i] != lit[i]) {
            return 0;
        }
        i++;
    }
    return i == alen && lit[i] == '\0';
}

static int copy_config_value(const char *src, size_t len, CHAR16 *dst, size_t cap, int path) {
    if (dst[0] || !len || len >= cap) return 0; /* duplicate, empty or truncated */
    if (path && src[0] != '/' && src[0] != '\\') return 0;

    size_t component = 0;
    int quoted = 0;
    for (size_t i = 0; i < len; i++) {
        uint8_t c = (uint8_t)src[i];
        if (c < ' ' || c > '~') return 0;
        if (c == '"') quoted = !quoted;
        if (path) {
            if (c == '/' || c == '\\') {
                if (i && (component == i || src[i - 1] == '.' || src[i - 1] == ' ')) return 0;
                component = i + 1;
                c = '\\';
            } else if (c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|') {
                return 0;
            }
        }
        dst[i] = c;
    }
    if (path && (component == len || src[len - 1] == '.')) return 0;
    if (quoted) return 0; /* It would hide the arguments that start_copy adds. */
    dst[len] = 0;
    return 1;
}

static EFI_STATUS parse_boot_config(const uint8_t *data, size_t len, MELODY_BOOT_CONFIG *cfg) {
    if (!data || !cfg || !len || len > MAX_CONFIG_BYTES) return EFI_INVALID_PARAMETER;
    memset(cfg, 0, sizeof(*cfg));
    size_t pos = 0;
    while (pos < len) {
        size_t line_start = pos;
        while (pos < len && data[pos] != '\n') {
            uint8_t c = data[pos++];
            if (c == '\r' && (pos == len || data[pos] == '\n')) break;
            if ((c < ' ' && c != '\t') || c > '~') return EFI_INVALID_PARAMETER;
        }
        size_t line_end = pos;
        if (pos < len && data[pos] == '\n') {
            pos++;
        }
        while (line_end > line_start && (data[line_end - 1] == '\r' || data[line_end - 1] == ' ' || data[line_end - 1] == '\t')) {
            line_end--;
        }
        while (line_start < line_end && (data[line_start] == ' ' || data[line_start] == '\t')) {
            line_start++;
        }
        if (line_start >= line_end || data[line_start] == '#') {
            continue;
        }

        size_t eq = line_start;
        while (eq < line_end && data[eq] != '=') {
            eq++;
        }
        if (eq >= line_end) return EFI_INVALID_PARAMETER;

        size_t key_end = eq;
        while (key_end > line_start && (data[key_end - 1] == ' ' || data[key_end - 1] == '\t')) {
            key_end--;
        }
        size_t val_start = eq + 1;
        while (val_start < line_end && (data[val_start] == ' ' || data[val_start] == '\t')) {
            val_start++;
        }

        const char *key = (const char *)(data + line_start);
        size_t key_len = key_end - line_start;
        const char *val = (const char *)(data + val_start);
        size_t val_len = line_end - val_start;

        int valid;
        if (ascii_eq_n(key, key_len, "kernel")) {
            valid = copy_config_value(val, val_len, cfg->KernelPath, MAX_PATH_CHARS, 1);
        } else if (ascii_eq_n(key, key_len, "initrd")) {
            valid = copy_config_value(val, val_len, cfg->InitrdPath, MAX_PATH_CHARS, 1);
        } else if (ascii_eq_n(key, key_len, "cmdline")) {
            valid = copy_config_value(val, val_len, cfg->Cmdline, MAX_CONFIG_CMDLINE_CHARS, 0);
        } else {
            return EFI_INVALID_PARAMETER;
        }
        if (!valid) return EFI_INVALID_PARAMETER;
    }
    return EFI_SUCCESS;
}

static EFI_STATUS read_esp_file(
    EFI_BOOT_SERVICES *bs,
    EFI_FILE_PROTOCOL *root,
    const CHAR16 *path,
    uint64_t max_bytes,
    uint8_t **out_buf,
    UINTN *out_size)
{
    *out_buf = NULL;
    *out_size = 0;

    EFI_FILE_PROTOCOL *file = NULL;
    EFI_STATUS st = root->Open(root, &file, path, EFI_FILE_MODE_READ, 0);
    if (EFI_IS_ERROR(st) || !file) {
        return EFI_IS_ERROR(st) ? st : EFI_NOT_FOUND;
    }

    /* A path component cannot exceed MAX_PATH_CHARS-1. EFI_FILE_INFO.Size includes the
     * variable name and its NUL, not the C struct's trailing alignment padding. */
    struct {
        EFI_FILE_INFO info;
        CHAR16 name_space[MAX_PATH_CHARS];
    } metadata;
    UINTN info_size = sizeof(metadata);
    st = file->GetInfo(file, &gEfiFileInfoGuid, &info_size, &metadata);
    if (EFI_IS_ERROR(st) || info_size > sizeof(metadata) ||
        info_size < offsetof(EFI_FILE_INFO, FileName) + sizeof(CHAR16) ||
        metadata.info.Size > info_size ||
        metadata.info.Size < offsetof(EFI_FILE_INFO, FileName) + sizeof(CHAR16) ||
        (metadata.info.Attribute & 0x10U) != 0) { /* EFI_FILE_DIRECTORY */
        file->Close(file);
        return EFI_IS_ERROR(st) ? st : EFI_LOAD_ERROR;
    }
    uint64_t file_size = metadata.info.FileSize;
    if (file_size == 0 || file_size > max_bytes) {
        file->Close(file);
        return EFI_INVALID_PARAMETER;
    }

    void *buf = NULL;
    st = bs->AllocatePool(EFI_LOADER_DATA, (UINTN)file_size, &buf);
    if (EFI_IS_ERROR(st) || !buf) {
        file->Close(file);
        return EFI_IS_ERROR(st) ? st : EFI_LOAD_ERROR;
    }

    UINTN total = 0;
    while (total < (UINTN)file_size) {
        UINTN chunk = (UINTN)file_size - total;
        st = file->Read(file, &chunk, (uint8_t *)buf + total);
        if (EFI_IS_ERROR(st) || chunk == 0 || chunk > file_size - total) {
            bs->FreePool(buf);
            file->Close(file);
            return EFI_IS_ERROR(st) ? st : EFI_LOAD_ERROR;
        }
        total += chunk;
    }

    file->Close(file);
    *out_buf = (uint8_t *)buf;
    *out_size = total;
    return EFI_SUCCESS;
}

/* Finds the GUID of the partition in the device path of the ESP. Returns 0 when it is not on a GPT disk. */
static int read_esp_path(const EFI_DEVICE_PATH_PROTOCOL *path, MELODY_LOADER *loader) {
    const uint8_t *p = (const uint8_t *)path;
    size_t length = 0;
    int found = 0;
    for (size_t index = 0; index < 128; index++) {
        const EFI_DEVICE_PATH_PROTOCOL *node = (const EFI_DEVICE_PATH_PROTOCOL *)(p + length);
        if (node->Type == 0x7FU) {
            loader->EspPath = path;
            loader->EspPathLength = length;
            return found && node->SubType == 0xFFU && node->Length == sizeof(*node);
        }
        if (node->Length < sizeof(*node) || length + node->Length > 0xFFFFU) return 0;
        if (node->Type == 0x04U && node->SubType == 0x01U && node->Length == sizeof(HARDDRIVE_DEVICE_PATH)) {
            const HARDDRIVE_DEVICE_PATH *partition = (const HARDDRIVE_DEVICE_PATH *)node;
            found = partition->SignatureType == 2U;
            memcpy(loader->EspGuid, partition->Signature, sizeof(loader->EspGuid));
        }
        length += node->Length;
    }
    return 0;
}

static EFI_DEVICE_PATH_PROTOCOL *build_file_device_path(const MELODY_LOADER *loader, const CHAR16 *file_path) {
    size_t path_size = (str16_len(file_path) + 1) * sizeof(CHAR16); /* at most MAX_PATH_CHARS */
    EFI_DEVICE_PATH_PROTOCOL file = { 0x04U, 0x04U, (uint16_t)(sizeof(file) + path_size) }; /* MEDIA_FILEPATH_DP */

    uint8_t *out = NULL;
    EFI_STATUS st = loader->SystemTable->BootServices->AllocatePool(
        EFI_LOADER_DATA, loader->EspPathLength + file.Length + sizeof(gLinuxInitrdDevicePath.End), (void **)&out);
    if (EFI_IS_ERROR(st) || !out) return NULL;

    uint8_t *end = out;
    memcpy(end, loader->EspPath, loader->EspPathLength);
    end += loader->EspPathLength;
    memcpy(end, &file, sizeof(file));
    memcpy(end + sizeof(file), file_path, path_size);
    end += file.Length;
    memcpy(end, &gLinuxInitrdDevicePath.End, sizeof(gLinuxInitrdDevicePath.End));
    return (EFI_DEVICE_PATH_PROTOCOL *)out;
}

static EFI_STATUS EFIAPI melody_initrd_load_file(
    EFI_LOAD_FILE2_PROTOCOL *This,
    EFI_DEVICE_PATH_PROTOCOL *FilePath,
    BOOLEAN BootPolicy,
    UINTN *BufferSize,
    void *Buffer)
{
    if (BootPolicy != 0) {
        return EFI_UNSUPPORTED;
    }
    if (!This || !FilePath || !BufferSize) return EFI_INVALID_PARAMETER;
    /* LocateDevicePath has consumed the vendor node; only End Entire may remain. */
    if (FilePath->Type != 0x7FU || FilePath->SubType != 0xFFU || FilePath->Length != sizeof(*FilePath))
        return EFI_NOT_FOUND;

    MELODY_INITRD_LOADER *loader = (MELODY_INITRD_LOADER *)This;
    if (!loader->Data || !loader->Size) return EFI_NOT_FOUND;
    if (!Buffer || *BufferSize < loader->Size) {
        *BufferSize = loader->Size;
        return EFI_BUFFER_TOO_SMALL;
    }

    memcpy(Buffer, loader->Data, loader->Size);
    *BufferSize = loader->Size;
    return EFI_SUCCESS;
}

/* The published protocols outlive one attempt to start a copy, so they are static.
 * The function pointer also gives the PE image a real relocation on both targets. */
static MELODY_INITRD_LOADER gInitrdLoader = { .Protocol = { .LoadFile = melody_initrd_load_file } };
static EFI_HANDLE gInitrdHandle;

static EFI_STATUS publish_initrd(EFI_BOOT_SERVICES *bs) {
    EFI_STATUS status = bs->InstallProtocolInterface(&gInitrdHandle, &gEfiDevicePathProtocolGuid,
                                                     EFI_NATIVE_INTERFACE, (void *)&gLinuxInitrdDevicePath);
    if (EFI_IS_ERROR(status)) return status;
    status = bs->InstallProtocolInterface(&gInitrdHandle, &gEfiLoadFile2ProtocolGuid,
                                          EFI_NATIVE_INTERFACE, &gInitrdLoader.Protocol);
    if (EFI_IS_ERROR(status))
        bs->UninstallProtocolInterface(gInitrdHandle, &gEfiDevicePathProtocolGuid, (void *)&gLinuxInitrdDevicePath);
    return status;
}

static void withdraw_initrd(EFI_BOOT_SERVICES *bs) {
    bs->UninstallProtocolInterface(gInitrdHandle, &gEfiLoadFile2ProtocolGuid, &gInitrdLoader.Protocol);
    bs->UninstallProtocolInterface(gInitrdHandle, &gEfiDevicePathProtocolGuid, (void *)&gLinuxInitrdDevicePath);
    gInitrdHandle = NULL;
}

/* Returns only when the files cannot be used, or when the firmware or the kernel refuses them. */
static void start_kernel(const MELODY_LOADER *loader, const MELODY_BOOT_CONFIG *cfg) {
    EFI_SYSTEM_TABLE *st = loader->SystemTable;
    EFI_BOOT_SERVICES *bs = st->BootServices;
    uint8_t *kernel_buf = NULL;
    UINTN kernel_size = 0;
    uint8_t *initrd_buf = NULL;
    UINTN initrd_size = 0;
    EFI_DEVICE_PATH_PROTOCOL *kernel_dp = NULL;
    EFI_HANDLE kernel_handle = NULL;

    const char *step = "Failed to read the kernel";
    EFI_STATUS status = read_esp_file(bs, loader->Root, cfg->KernelPath, MAX_KERNEL_BYTES, &kernel_buf, &kernel_size);
    if (EFI_IS_ERROR(status)) goto cleanup;

    step = "Failed to read the initramfs";
    status = read_esp_file(bs, loader->Root, cfg->InitrdPath, MAX_INITRD_BYTES, &initrd_buf, &initrd_size);
    if (EFI_IS_ERROR(status)) goto cleanup;
    gInitrdLoader.Data = initrd_buf;
    gInitrdLoader.Size = initrd_size;

    step = "The firmware refuses the kernel";
    status = EFI_LOAD_ERROR;
    kernel_dp = build_file_device_path(loader, cfg->KernelPath);
    if (!kernel_dp) goto cleanup;
    status = bs->LoadImage(0, loader->Image, kernel_dp, kernel_buf, kernel_size, &kernel_handle);
    if (EFI_IS_ERROR(status) || !kernel_handle) goto cleanup;

    step = "Could not set the kernel command line";
    EFI_LOADED_IMAGE_PROTOCOL *kernel_img = NULL;
    status = bs->HandleProtocol(kernel_handle, &gEfiLoadedImageProtocolGuid, (void **)&kernel_img);
    if (EFI_IS_ERROR(status) || !kernel_img) goto cleanup;
    kernel_img->LoadOptions = (void *)cfg->Cmdline;
    kernel_img->LoadOptionsSize = (uint32_t)((str16_len(cfg->Cmdline) + 1) * sizeof(CHAR16));
    bs->FreePool(kernel_buf);
    kernel_buf = NULL;

    step = "The kernel returned";
    status = bs->StartImage(kernel_handle, NULL, NULL);
    kernel_handle = NULL; /* StartImage unloads an application that returns. A kernel that starts never returns. */

cleanup:
    print_error(st, step, status);
    gInitrdLoader.Data = NULL;
    gInitrdLoader.Size = 0;
    if (kernel_handle) bs->UnloadImage(kernel_handle);
    if (kernel_dp) bs->FreePool(kernel_dp);
    if (initrd_buf) bs->FreePool(initrd_buf);
    if (kernel_buf) bs->FreePool(kernel_buf);
}

static EFI_STATUS read_config(const MELODY_LOADER *loader, const CHAR16 *path, MELODY_BOOT_CONFIG *cfg) {
    EFI_BOOT_SERVICES *bs = loader->SystemTable->BootServices;
    uint8_t *data;
    UINTN size;
    cfg->KernelPath[0] = cfg->InitrdPath[0] = cfg->Cmdline[0] = 0;
    EFI_STATUS status = read_esp_file(bs, loader->Root, path, MAX_CONFIG_BYTES, &data, &size);
    if (EFI_IS_ERROR(status)) return status;
    status = parse_boot_config(data, size, cfg);
    bs->FreePool(data);
    return status;
}

/* Returns 0 when the command line gets too long. */
static int append(CHAR16 *cmdline, const CHAR16 *text) {
    size_t length = str16_len(cmdline);
    size_t added = str16_len(text);
    if (length + added >= MAX_CMDLINE_CHARS) return 0;
    memcpy(cmdline + length, text, (added + 1) * sizeof(CHAR16));
    return 1;
}

/* The usual text of a GUID. Its first three numbers are little-endian. */
static void format_guid(const uint8_t guid[16], CHAR16 text[37]) {
    static const uint8_t order[16] = { 3, 2, 1, 0, 5, 4, 7, 6, 8, 9, 10, 11, 12, 13, 14, 15 };
    static const char hex[] = "0123456789abcdef";
    for (size_t i = 0; i < 16; i++) {
        if (i == 4 || i == 6 || i == 8 || i == 10) *text++ = L'-';
        *text++ = (CHAR16)hex[guid[order[i]] >> 4];
        *text++ = (CHAR16)hex[guid[order[i]] & 0xFU];
    }
    *text = 0;
}

/* Starts copy A or B. 'why' ends the argument that tells PID 1 about it. Returns only when the copy cannot start. */
static void start_copy(const MELODY_LOADER *loader, char letter, const CHAR16 *why) {
    static MELODY_BOOT_CONFIG cfg;
    static MELODY_BOOT_CONFIG machine;
    EFI_SYSTEM_TABLE *st = loader->SystemTable;
    CHAR16 path[] = L"\\melody\\?\\boot.cfg";
    CHAR16 name[] = L"?";
    CHAR16 guid[37];
    path[8] = (CHAR16)(letter - 'A' + 'a');
    name[0] = (CHAR16)letter;
    format_guid(loader->EspGuid, guid);

    st->BootServices->SetWatchdogTimer(START_TIMEOUT_SECONDS, START_TIMEOUT_CODE, 0, NULL);
    print_ascii(st, letter == 'A' ? "[melody_boot] Starting copy A\n" : "[melody_boot] Starting copy B\n");
    EFI_STATUS status = read_config(loader, path, &cfg);
    if (!EFI_IS_ERROR(status) && (!cfg.KernelPath[0] || !cfg.InitrdPath[0] || !cfg.Cmdline[0])) status = EFI_LOAD_ERROR;
    if (EFI_IS_ERROR(status)) {
        print_error(st, "This copy has no valid boot.cfg", status);
        return;
    }

    /* A machine.cfg that is damaged or too long must not keep both copies from starting. */
    status = read_config(loader, L"\\melody\\machine.cfg", &machine);
    if (!EFI_IS_ERROR(status) && str16_len(cfg.Cmdline) + 1 + str16_len(machine.Cmdline) >= MAX_CONFIG_CMDLINE_CHARS)
        status = EFI_BUFFER_TOO_SMALL;
    if (EFI_IS_ERROR(status)) machine.Cmdline[0] = 0;
    if (EFI_IS_ERROR(status) && status != EFI_NOT_FOUND) print_error(st, "Ignored machine.cfg", status);

    if ((machine.Cmdline[0] && (!append(cfg.Cmdline, L" ") || !append(cfg.Cmdline, machine.Cmdline))) ||
        !append(cfg.Cmdline, L" melody.esp=") || !append(cfg.Cmdline, guid) ||
        !append(cfg.Cmdline, L" melody.copy=") || !append(cfg.Cmdline, name) || !append(cfg.Cmdline, why)) {
        print_error(st, "The kernel command line is too long", EFI_INVALID_PARAMETER);
        return;
    }

    start_kernel(loader, &cfg);
}

/* A missing or wrong file means A. */
static char read_default(const MELODY_LOADER *loader) {
    EFI_BOOT_SERVICES *bs = loader->SystemTable->BootServices;
    uint8_t *data;
    UINTN size;
    if (EFI_IS_ERROR(read_esp_file(bs, loader->Root, L"\\melody\\default", MAX_CONFIG_BYTES, &data, &size))) return 'A';
    char letter = data[0] == 'B' ? 'B' : 'A';
    bs->FreePool(data);
    return letter;
}

/* Returns the letter of an order for this disk, after its deletion, or 0. An order that stays
 * would start a broken copy for ever, so it does not count. */
static char take_boot_once(const MELODY_LOADER *loader) {
    EFI_RUNTIME_SERVICES *rs = loader->SystemTable->RuntimeServices;
    uint8_t order[1 + sizeof(loader->EspGuid)];
    UINTN size = sizeof(order);
    uint32_t attributes = 0;
    if (!rs || EFI_IS_ERROR(rs->GetVariable(gBootOnceName, &gBootOnceVendorGuid, &attributes, &size, order)) ||
        size != sizeof(order)) return 0;
    for (size_t i = 0; i < sizeof(loader->EspGuid); i++) {
        if (order[1 + i] != loader->EspGuid[i]) return 0; /* The order is for another disk. */
    }

    EFI_STATUS status = rs->SetVariable(gBootOnceName, &gBootOnceVendorGuid, attributes, 0, NULL);
    if (!EFI_IS_ERROR(status)) {
        uint8_t left[sizeof(order)];
        size = sizeof(left);
        if (rs->GetVariable(gBootOnceName, &gBootOnceVendorGuid, &attributes, &size, left) == EFI_NOT_FOUND)
            return (char)order[0];
        status = EFI_LOAD_ERROR;
    }
    print_error(loader->SystemTable, "Ignored the order to start a copy once: it cannot be deleted", status);
    return 0;
}

EFI_STATUS EFIAPI EfiMain(EFI_HANDLE ImageHandle, EFI_SYSTEM_TABLE *SystemTable) {
    if (!SystemTable || !SystemTable->BootServices) {
        return EFI_INVALID_PARAMETER;
    }

    EFI_BOOT_SERVICES *bs = SystemTable->BootServices;
    print_ascii(SystemTable, "[melody_boot] XenoAtom.Melody UEFI loader starting...\n");

    MELODY_LOADER loader = { .Image = ImageHandle, .SystemTable = SystemTable };
    EFI_LOADED_IMAGE_PROTOCOL *loaded = NULL;
    EFI_DEVICE_PATH_PROTOCOL *esp_dp = NULL;
    EFI_SIMPLE_FILE_SYSTEM_PROTOCOL *sfs = NULL;
    EFI_STATUS status = bs->HandleProtocol(ImageHandle, &gEfiLoadedImageProtocolGuid, (void **)&loaded);
    if (!EFI_IS_ERROR(status) && loaded)
        status = bs->HandleProtocol(loaded->DeviceHandle, &gEfiDevicePathProtocolGuid, (void **)&esp_dp);
    if (!EFI_IS_ERROR(status) && esp_dp)
        status = bs->HandleProtocol(loaded->DeviceHandle, &gEfiSimpleFileSystemProtocolGuid, (void **)&sfs);
    if (!EFI_IS_ERROR(status) && sfs)
        status = sfs->OpenVolume(sfs, &loader.Root);
    if (EFI_IS_ERROR(status) || !loader.Root) {
        if (!EFI_IS_ERROR(status)) status = EFI_LOAD_ERROR;
        print_error(SystemTable, "Failed to open the EFI system partition", status);
        return status;
    }

    if (!read_esp_path(esp_dp, &loader)) {
        status = EFI_UNSUPPORTED; /* PID 1 finds the disk by the GUID of this partition. */
        print_error(SystemTable, "This is not a partition of a GPT disk", status);
    } else if (EFI_IS_ERROR(status = publish_initrd(bs))) {
        print_error(SystemTable, "Failed to install the Linux initrd LoadFile2 protocol", status);
    } else {
        char first = read_default(&loader);
        char other = first == 'A' ? 'B' : 'A';
        int refused = 0;
        if (take_boot_once(&loader) == other) {
            start_copy(&loader, other, L",trial");
            refused = 1;
        }
        start_copy(&loader, first, refused ? L",fallback" : L"");
        start_copy(&loader, other, L",only");

        print_ascii(SystemTable, "[melody_boot] No copy of Melody can start.\n");
        withdraw_initrd(bs);
        status = EFI_LOAD_ERROR;
    }

    loader.Root->Close(loader.Root);
    return status;
}
