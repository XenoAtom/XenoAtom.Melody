/*
 * Copyright (c) Alexandre Mutel. All rights reserved.
 * Licensed under the BSD-Clause 2 license.
 * See license.txt file in the project root for full license information.
 *
 * Freestanding UEFI chainloader for XenoAtom.Melody (x86_64 & aarch64).
 * Reads /EFI/BOOT/melody-boot.cfg from the boot ESP, exposes the initramfs via
 * Linux's EFI_LOAD_FILE2_PROTOCOL (LINUX_EFI_INITRD_MEDIA_GUID), and launches
 * the CONFIG_EFI_STUB Linux kernel via BS->LoadImage + BS->StartImage.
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

#define MAX_CONFIG_BYTES          16384U
#define MAX_PATH_CHARS            256U
#define MAX_CMDLINE_CHARS         2048U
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
    EFI_TABLE_HEADER                 Hdr;
    CHAR16                          *FirmwareVendor;
    uint32_t                         FirmwareRevision;
    EFI_HANDLE                       ConsoleInHandle;
    void                            *ConIn;
    EFI_HANDLE                       ConsoleOutHandle;
    EFI_SIMPLE_TEXT_OUTPUT_PROTOCOL *ConOut;
    EFI_HANDLE                       StandardErrorHandle;
    EFI_SIMPLE_TEXT_OUTPUT_PROTOCOL *StdErr;
    void                            *RuntimeServices;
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
_Static_assert(offsetof(EFI_SYSTEM_TABLE, BootServices) == 96, "system table ABI");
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
    CHAR16 FallbackKernelPath[MAX_PATH_CHARS];
    CHAR16 FallbackInitrdPath[MAX_PATH_CHARS];
    CHAR16 FallbackCmdline[MAX_CMDLINE_CHARS];
} MELODY_BOOT_CONFIG;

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
    for (size_t i = 0; i < len; i++) {
        uint8_t c = (uint8_t)src[i];
        if (c < ' ' || c > '~') return 0;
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
            valid = copy_config_value(val, val_len, cfg->Cmdline, MAX_CMDLINE_CHARS, 0);
        } else if (ascii_eq_n(key, key_len, "kernel.fallback")) {
            valid = copy_config_value(val, val_len, cfg->FallbackKernelPath, MAX_PATH_CHARS, 1);
        } else if (ascii_eq_n(key, key_len, "initrd.fallback")) {
            valid = copy_config_value(val, val_len, cfg->FallbackInitrdPath, MAX_PATH_CHARS, 1);
        } else if (ascii_eq_n(key, key_len, "cmdline.fallback")) {
            valid = copy_config_value(val, val_len, cfg->FallbackCmdline, MAX_CMDLINE_CHARS, 0);
        } else {
            return EFI_INVALID_PARAMETER;
        }
        if (!valid) return EFI_INVALID_PARAMETER;
    }
    if (!cfg->KernelPath[0] || !cfg->InitrdPath[0] ||
        (!cfg->FallbackKernelPath[0] && (cfg->FallbackInitrdPath[0] || cfg->FallbackCmdline[0]))) {
        return EFI_INVALID_PARAMETER;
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

static EFI_DEVICE_PATH_PROTOCOL *build_file_device_path(
    EFI_BOOT_SERVICES *bs,
    const EFI_DEVICE_PATH_PROTOCOL *dev_dp,
    const CHAR16 *file_path)
{
    if (!dev_dp || !file_path || !file_path[0]) return NULL;
    size_t dev_len = 0;
    const uint8_t *p = (const uint8_t *)dev_dp;
    for (size_t index = 0; ; index++) {
        if (index >= 128) return NULL;
        const EFI_DEVICE_PATH_PROTOCOL *node = (const EFI_DEVICE_PATH_PROTOCOL *)p;
        if (node->Type == 0x7FU) {
            if (node->SubType != 0xFFU || node->Length != sizeof(*node)) return NULL;
            break;
        }
        if (node->Length < sizeof(*node) || dev_len + node->Length > 0xFFFFU) return NULL;
        dev_len += node->Length;
        p += node->Length;
    }

    size_t path_chars = str16_len(file_path) + 1;
    size_t fp_node_len = sizeof(EFI_DEVICE_PATH_PROTOCOL) + path_chars * sizeof(CHAR16);
    if (fp_node_len > 0xFFFFU) {
        return NULL;
    }
    size_t total_len = dev_len + fp_node_len + sizeof(EFI_DEVICE_PATH_PROTOCOL);

    uint8_t *out = NULL;
    EFI_STATUS st = bs->AllocatePool(EFI_LOADER_DATA, total_len, (void **)&out);
    if (EFI_IS_ERROR(st) || !out) {
        return NULL;
    }

    size_t off = 0;
    if (dev_len > 0) {
        memcpy(out, dev_dp, dev_len);
        off += dev_len;
    }

    EFI_DEVICE_PATH_PROTOCOL fp_hdr;
    fp_hdr.Type = 0x04U;    /* MEDIA_DEVICE_PATH */
    fp_hdr.SubType = 0x04U; /* MEDIA_FILEPATH_DP */
    fp_hdr.Length = (uint16_t)fp_node_len;
    memcpy(out + off, &fp_hdr, sizeof(fp_hdr));
    off += sizeof(fp_hdr);

    memcpy(out + off, file_path, path_chars * sizeof(CHAR16));
    off += path_chars * sizeof(CHAR16);

    EFI_DEVICE_PATH_PROTOCOL end_hdr;
    end_hdr.Type = 0x7FU;
    end_hdr.SubType = 0xFFU;
    end_hdr.Length = (uint16_t)sizeof(end_hdr);
    memcpy(out + off, &end_hdr, sizeof(end_hdr));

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

/* A published protocol must not point into a transient boot attempt's stack frame.
 * Its function pointer also gives the PE image a real relocation on both targets. */
static MELODY_INITRD_LOADER gInitrdLoader = { .Protocol = { .LoadFile = melody_initrd_load_file } };
static EFI_HANDLE gInitrdHandle;

static EFI_STATUS try_boot_entry(
    EFI_HANDLE image_handle,
    EFI_SYSTEM_TABLE *st,
    EFI_FILE_PROTOCOL *root,
    const EFI_DEVICE_PATH_PROTOCOL *esp_dp,
    const CHAR16 *kernel_path,
    const CHAR16 *initrd_path,
    const CHAR16 *cmdline)
{
    EFI_BOOT_SERVICES *bs = st->BootServices;
    uint8_t *kernel_buf = NULL;
    UINTN kernel_size = 0;
    uint8_t *initrd_buf = NULL;
    UINTN initrd_size = 0;
    EFI_DEVICE_PATH_PROTOCOL *kernel_dp = NULL;
    EFI_HANDLE kernel_handle = NULL;
    int initrd_installed = 0;

    EFI_STATUS status = read_esp_file(bs, root, kernel_path, MAX_KERNEL_BYTES, &kernel_buf, &kernel_size);
    if (EFI_IS_ERROR(status)) {
        print_ascii(st, "[melody_boot] Failed to read kernel image: ");
        print_hex64(st, status);
        print_ascii(st, "\n");
        return status;
    }

    status = read_esp_file(bs, root, initrd_path, MAX_INITRD_BYTES, &initrd_buf, &initrd_size);
    if (EFI_IS_ERROR(status)) {
        print_ascii(st, "[melody_boot] Failed to read initramfs image: ");
        print_hex64(st, status);
        print_ascii(st, "\n");
        goto cleanup;
    }

    kernel_dp = build_file_device_path(bs, esp_dp, kernel_path);
    if (!kernel_dp) {
        status = EFI_LOAD_ERROR;
        goto cleanup;
    }

    status = bs->InstallProtocolInterface(&gInitrdHandle, &gEfiDevicePathProtocolGuid,
                                          EFI_NATIVE_INTERFACE, (void *)&gLinuxInitrdDevicePath);
    if (EFI_IS_ERROR(status)) goto cleanup;
    gInitrdLoader.Data = initrd_buf;
    gInitrdLoader.Size = initrd_size;
    status = bs->InstallProtocolInterface(&gInitrdHandle, &gEfiLoadFile2ProtocolGuid,
                                          EFI_NATIVE_INTERFACE, &gInitrdLoader.Protocol);
    if (EFI_IS_ERROR(status)) {
        print_ascii(st, "[melody_boot] Failed to install Linux initrd LoadFile2 protocol.\n");
        goto cleanup;
    }
    initrd_installed = 1;

    status = bs->LoadImage(0, image_handle, kernel_dp, kernel_buf, kernel_size, &kernel_handle);
    if (EFI_IS_ERROR(status) || !kernel_handle) {
        if (!EFI_IS_ERROR(status)) status = EFI_LOAD_ERROR;
        print_ascii(st, "[melody_boot] BS->LoadImage failed for Linux EFI stub: ");
        print_hex64(st, status);
        print_ascii(st, "\n");
        goto cleanup;
    }

    bs->FreePool(kernel_buf);
    kernel_buf = NULL;
    EFI_LOADED_IMAGE_PROTOCOL *kernel_img = NULL;
    status = bs->HandleProtocol(kernel_handle, &gEfiLoadedImageProtocolGuid, (void **)&kernel_img);
    if (EFI_IS_ERROR(status) || !kernel_img) {
        if (!EFI_IS_ERROR(status)) status = EFI_LOAD_ERROR;
        print_ascii(st, "[melody_boot] Could not set kernel load options.\n");
        goto cleanup;
    }
    kernel_img->LoadOptions = (void *)cmdline;
    kernel_img->LoadOptionsSize = (uint32_t)((str16_len(cmdline) + 1) * sizeof(CHAR16));

    print_ascii(st, "[melody_boot] Starting Melody Linux EFI stub...\n");
    status = bs->StartImage(kernel_handle, NULL, NULL);
    /* Returning applications are unloaded by StartImage. A successful OS handoff never returns. */
    kernel_handle = NULL;
    print_ascii(st, "[melody_boot] Linux EFI stub returned: ");
    print_hex64(st, status);
    print_ascii(st, "\n");

cleanup:
    if (kernel_handle) {
        bs->UnloadImage(kernel_handle);
    }
    if (gInitrdHandle) {
        EFI_STATUS removed = EFI_SUCCESS;
        if (initrd_installed)
            removed = bs->UninstallProtocolInterface(gInitrdHandle, &gEfiLoadFile2ProtocolGuid, &gInitrdLoader.Protocol);
        gInitrdLoader.Data = NULL;
        gInitrdLoader.Size = 0;
        if (!EFI_IS_ERROR(removed))
            removed = bs->UninstallProtocolInterface(gInitrdHandle, &gEfiDevicePathProtocolGuid, (void *)&gLinuxInitrdDevicePath);
        if (EFI_IS_ERROR(removed)) {
            print_ascii(st, "[melody_boot] Failed to remove initrd protocol; suppressing fallback.\n");
            status = removed;
        } else {
            gInitrdHandle = NULL;
        }
    }
    if (kernel_dp) {
        bs->FreePool(kernel_dp);
    }
    if (initrd_buf) {
        bs->FreePool(initrd_buf);
    }
    if (kernel_buf) {
        bs->FreePool(kernel_buf);
    }
    return EFI_IS_ERROR(status) ? status : EFI_LOAD_ERROR;
}

EFI_STATUS EFIAPI EfiMain(EFI_HANDLE ImageHandle, EFI_SYSTEM_TABLE *SystemTable) {
    if (!SystemTable || !SystemTable->BootServices) {
        return EFI_INVALID_PARAMETER;
    }

    EFI_BOOT_SERVICES *bs = SystemTable->BootServices;
    bs->SetWatchdogTimer(0, 0, 0, NULL);

    print_ascii(SystemTable, "[melody_boot] XenoAtom.Melody UEFI loader starting...\n");

    EFI_LOADED_IMAGE_PROTOCOL *loaded = NULL;
    EFI_STATUS status = bs->HandleProtocol(ImageHandle, &gEfiLoadedImageProtocolGuid, (void **)&loaded);
    if (EFI_IS_ERROR(status) || !loaded || !loaded->DeviceHandle) {
        print_ascii(SystemTable, "[melody_boot] Failed to resolve EFI_LOADED_IMAGE_PROTOCOL.\n");
        return EFI_IS_ERROR(status) ? status : EFI_LOAD_ERROR;
    }

    EFI_DEVICE_PATH_PROTOCOL *esp_dp = NULL;
    status = bs->HandleProtocol(loaded->DeviceHandle, &gEfiDevicePathProtocolGuid, (void **)&esp_dp);
    if (EFI_IS_ERROR(status) || !esp_dp) return EFI_IS_ERROR(status) ? status : EFI_LOAD_ERROR;

    EFI_SIMPLE_FILE_SYSTEM_PROTOCOL *sfs = NULL;
    status = bs->HandleProtocol(loaded->DeviceHandle, &gEfiSimpleFileSystemProtocolGuid, (void **)&sfs);
    if (EFI_IS_ERROR(status) || !sfs || !sfs->OpenVolume) {
        print_ascii(SystemTable, "[melody_boot] Failed to open boot ESP filesystem protocol.\n");
        return EFI_IS_ERROR(status) ? status : EFI_LOAD_ERROR;
    }

    EFI_FILE_PROTOCOL *root = NULL;
    status = sfs->OpenVolume(sfs, &root);
    if (EFI_IS_ERROR(status) || !root) {
        print_ascii(SystemTable, "[melody_boot] OpenVolume failed.\n");
        return EFI_IS_ERROR(status) ? status : EFI_LOAD_ERROR;
    }

    static const CHAR16 kConfigPath[] = L"\\EFI\\BOOT\\melody-boot.cfg";
    uint8_t *cfg_buf = NULL;
    UINTN cfg_size = 0;
    MELODY_BOOT_CONFIG *cfg = NULL;
    status = bs->AllocatePool(EFI_LOADER_DATA, sizeof(MELODY_BOOT_CONFIG), (void **)&cfg);
    if (EFI_IS_ERROR(status) || !cfg) {
        root->Close(root);
        return EFI_IS_ERROR(status) ? status : EFI_LOAD_ERROR;
    }
    memset(cfg, 0, sizeof(*cfg));

    status = read_esp_file(bs, root, kConfigPath, MAX_CONFIG_BYTES, &cfg_buf, &cfg_size);
    if (status == EFI_NOT_FOUND) {
        print_ascii(SystemTable, "[melody_boot] Config not found; using default /melody paths.\n");
        static const CHAR16 kernel[] = L"\\melody\\vmlinuz";
        static const CHAR16 initrd[] = L"\\melody\\initramfs.cpio.zst";
        memcpy(cfg->KernelPath, kernel, sizeof(kernel));
        memcpy(cfg->InitrdPath, initrd, sizeof(initrd));
        status = EFI_SUCCESS;
    } else if (!EFI_IS_ERROR(status)) {
        status = parse_boot_config(cfg_buf, cfg_size, cfg);
        bs->FreePool(cfg_buf);
    }
    if (EFI_IS_ERROR(status)) {
        print_ascii(SystemTable, "[melody_boot] Invalid or unreadable melody-boot.cfg: ");
        print_hex64(SystemTable, status);
        print_ascii(SystemTable, "\n");
        bs->FreePool(cfg);
        root->Close(root);
        return status;
    }

    if (!cfg->Cmdline[0]) {
#if defined(__aarch64__)
        static const CHAR16 def_cmd[] = L"console=ttyAMA0 rdinit=/init melody.os=auto";
#else
        static const CHAR16 def_cmd[] = L"console=ttyS0 rdinit=/init melody.os=auto";
#endif
        memcpy(cfg->Cmdline, def_cmd, sizeof(def_cmd));
    }

    status = try_boot_entry(ImageHandle, SystemTable, root, esp_dp, cfg->KernelPath, cfg->InitrdPath, cfg->Cmdline);
    if (EFI_IS_ERROR(status) && !gInitrdHandle && cfg->FallbackKernelPath[0] != 0) {
        print_ascii(SystemTable, "[melody_boot] Primary boot failed; trying fallback entry...\n");
        const CHAR16 *fb_initrd = cfg->FallbackInitrdPath[0] != 0 ? cfg->FallbackInitrdPath : cfg->InitrdPath;
        const CHAR16 *fb_cmd = cfg->FallbackCmdline[0] != 0 ? cfg->FallbackCmdline : cfg->Cmdline;
        status = try_boot_entry(ImageHandle, SystemTable, root, esp_dp, cfg->FallbackKernelPath, fb_initrd, fb_cmd);
    }

    bs->FreePool(cfg);
    root->Close(root);
    return status;
}
