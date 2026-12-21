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
#else
#define EFIAPI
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

static void copy_ascii_to_u16(const char *src, size_t len, CHAR16 *dst, size_t cap, int convert_slashes) {
    size_t out = 0;
    if (convert_slashes && len > 0 && src[0] != '/' && src[0] != '\\' && out + 1 < cap) {
        dst[out++] = L'\\';
    }
    for (size_t i = 0; i < len && out + 1 < cap; i++) {
        uint8_t ch = (uint8_t)src[i];
        if (convert_slashes && ch == '/') {
            dst[out++] = L'\\';
        } else {
            dst[out++] = (CHAR16)ch;
        }
    }
    dst[out] = 0;
}

static void parse_boot_config(const uint8_t *data, size_t len, MELODY_BOOT_CONFIG *cfg) {
    memset(cfg, 0, sizeof(*cfg));
    size_t pos = 0;
    while (pos < len) {
        size_t line_start = pos;
        while (pos < len && data[pos] != '\n') {
            pos++;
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
        if (eq >= line_end) {
            continue;
        }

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

        if (ascii_eq_n(key, key_len, "kernel")) {
            copy_ascii_to_u16(val, val_len, cfg->KernelPath, MAX_PATH_CHARS, 1);
        } else if (ascii_eq_n(key, key_len, "initrd")) {
            copy_ascii_to_u16(val, val_len, cfg->InitrdPath, MAX_PATH_CHARS, 1);
        } else if (ascii_eq_n(key, key_len, "cmdline")) {
            copy_ascii_to_u16(val, val_len, cfg->Cmdline, MAX_CMDLINE_CHARS, 0);
        } else if (ascii_eq_n(key, key_len, "kernel.fallback")) {
            copy_ascii_to_u16(val, val_len, cfg->FallbackKernelPath, MAX_PATH_CHARS, 1);
        } else if (ascii_eq_n(key, key_len, "initrd.fallback")) {
            copy_ascii_to_u16(val, val_len, cfg->FallbackInitrdPath, MAX_PATH_CHARS, 1);
        } else if (ascii_eq_n(key, key_len, "cmdline.fallback")) {
            copy_ascii_to_u16(val, val_len, cfg->FallbackCmdline, MAX_CMDLINE_CHARS, 0);
        }
    }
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

    UINTN info_size = 0;
    st = file->GetInfo(file, &gEfiFileInfoGuid, &info_size, NULL);
    if (st != EFI_BUFFER_TOO_SMALL || info_size < sizeof(EFI_FILE_INFO)) {
        file->Close(file);
        return EFI_IS_ERROR(st) ? st : EFI_LOAD_ERROR;
    }

    void *info_raw = NULL;
    st = bs->AllocatePool(EFI_LOADER_DATA, info_size, &info_raw);
    if (EFI_IS_ERROR(st) || !info_raw) {
        file->Close(file);
        return EFI_IS_ERROR(st) ? st : EFI_LOAD_ERROR;
    }

    st = file->GetInfo(file, &gEfiFileInfoGuid, &info_size, info_raw);
    uint64_t file_size = 0;
    if (!EFI_IS_ERROR(st)) {
        file_size = ((const EFI_FILE_INFO *)info_raw)->FileSize;
    }
    bs->FreePool(info_raw);

    if (EFI_IS_ERROR(st)) {
        file->Close(file);
        return st;
    }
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
        if (EFI_IS_ERROR(st) || chunk == 0) {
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
    size_t dev_len = 0;
    if (dev_dp) {
        const uint8_t *p = (const uint8_t *)dev_dp;
        for (size_t guard = 0; guard < 128; guard++) {
            const EFI_DEVICE_PATH_PROTOCOL *node = (const EFI_DEVICE_PATH_PROTOCOL *)p;
            if (node->Length < sizeof(EFI_DEVICE_PATH_PROTOCOL)) {
                return NULL;
            }
            if (node->Type == 0x7FU && node->SubType == 0xFFU) {
                break;
            }
            dev_len += node->Length;
            p += node->Length;
        }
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
    (void)FilePath;
    if (BootPolicy != 0) {
        return EFI_UNSUPPORTED;
    }
    if (!This || !BufferSize) {
        return EFI_INVALID_PARAMETER;
    }

    MELODY_INITRD_LOADER *loader = (MELODY_INITRD_LOADER *)This;
    if (!Buffer || *BufferSize < loader->Size) {
        *BufferSize = loader->Size;
        return EFI_BUFFER_TOO_SMALL;
    }

    memcpy(Buffer, loader->Data, loader->Size);
    *BufferSize = loader->Size;
    return EFI_SUCCESS;
}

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
    EFI_HANDLE initrd_handle = NULL;
    EFI_HANDLE kernel_handle = NULL;
    int initrd_installed = 0;

    EFI_STATUS status = read_esp_file(bs, root, kernel_path, MAX_KERNEL_BYTES, &kernel_buf, &kernel_size);
    if (EFI_IS_ERROR(status)) {
        print_ascii(st, "[melody_boot] Failed to read kernel image: ");
        print_hex64(st, status);
        print_ascii(st, "\n");
        return status;
    }

    MELODY_INITRD_LOADER initrd_loader;
    memset(&initrd_loader, 0, sizeof(initrd_loader));

    if (initrd_path && initrd_path[0] != 0) {
        status = read_esp_file(bs, root, initrd_path, MAX_INITRD_BYTES, &initrd_buf, &initrd_size);
        if (EFI_IS_ERROR(status)) {
            print_ascii(st, "[melody_boot] Failed to read initramfs image: ");
            print_hex64(st, status);
            print_ascii(st, "\n");
            bs->FreePool(kernel_buf);
            return status;
        }

        initrd_loader.Protocol.LoadFile = melody_initrd_load_file;
        initrd_loader.Data = initrd_buf;
        initrd_loader.Size = initrd_size;

        status = bs->InstallProtocolInterface(
            &initrd_handle,
            &gEfiDevicePathProtocolGuid,
            EFI_NATIVE_INTERFACE,
            (void *)&gLinuxInitrdDevicePath);
        if (!EFI_IS_ERROR(status)) {
            status = bs->InstallProtocolInterface(
                &initrd_handle,
                &gEfiLoadFile2ProtocolGuid,
                EFI_NATIVE_INTERFACE,
                &initrd_loader.Protocol);
            if (!EFI_IS_ERROR(status)) {
                initrd_installed = 1;
            } else {
                bs->UninstallProtocolInterface(initrd_handle, &gEfiDevicePathProtocolGuid, (void *)&gLinuxInitrdDevicePath);
            }
        }

        if (!initrd_installed) {
            print_ascii(st, "[melody_boot] Failed to install Linux initrd LoadFile2 protocol: ");
            print_hex64(st, status);
            print_ascii(st, "\n");
            bs->FreePool(initrd_buf);
            bs->FreePool(kernel_buf);
            return status;
        }
    }

    kernel_dp = build_file_device_path(bs, esp_dp, kernel_path);
    status = bs->LoadImage(0, image_handle, kernel_dp, kernel_buf, kernel_size, &kernel_handle);
    if (EFI_IS_ERROR(status) || !kernel_handle) {
        print_ascii(st, "[melody_boot] BS->LoadImage failed for Linux EFI stub: ");
        print_hex64(st, status);
        print_ascii(st, "\n");
        goto cleanup;
    }

    if (cmdline && cmdline[0] != 0) {
        EFI_LOADED_IMAGE_PROTOCOL *kernel_img = NULL;
        status = bs->HandleProtocol(kernel_handle, &gEfiLoadedImageProtocolGuid, (void **)&kernel_img);
        if (!EFI_IS_ERROR(status) && kernel_img) {
            size_t cmd_bytes = (str16_len(cmdline) + 1) * sizeof(CHAR16);
            kernel_img->LoadOptions = (void *)cmdline;
            kernel_img->LoadOptionsSize = (uint32_t)cmd_bytes;
        }
    }

    print_ascii(st, "[melody_boot] Starting Melody Linux EFI stub...\n");
    status = bs->StartImage(kernel_handle, NULL, NULL);
    print_ascii(st, "[melody_boot] Linux EFI stub returned: ");
    print_hex64(st, status);
    print_ascii(st, "\n");

cleanup:
    if (kernel_handle) {
        bs->UnloadImage(kernel_handle);
    }
    if (initrd_installed) {
        bs->UninstallProtocolInterface(initrd_handle, &gEfiLoadFile2ProtocolGuid, &initrd_loader.Protocol);
        bs->UninstallProtocolInterface(initrd_handle, &gEfiDevicePathProtocolGuid, (void *)&gLinuxInitrdDevicePath);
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
    return status;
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
    (void)bs->HandleProtocol(loaded->DeviceHandle, &gEfiDevicePathProtocolGuid, (void **)&esp_dp);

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
    if (!EFI_IS_ERROR(status) && cfg_buf) {
        parse_boot_config(cfg_buf, cfg_size, cfg);
        bs->FreePool(cfg_buf);
    } else {
        print_ascii(SystemTable, "[melody_boot] Config not found; using default /melody paths.\n");
    }

    if (cfg->KernelPath[0] == 0) {
        copy_ascii_to_u16("/melody/vmlinuz", 15, cfg->KernelPath, MAX_PATH_CHARS, 1);
    }
    if (cfg->InitrdPath[0] == 0) {
        copy_ascii_to_u16("/melody/initramfs.cpio.zst", 26, cfg->InitrdPath, MAX_PATH_CHARS, 1);
    }
    if (cfg->Cmdline[0] == 0) {
#if defined(__aarch64__)
        const char *def_cmd = "console=ttyAMA0 rdinit=/init melody.os=auto";
#else
        const char *def_cmd = "console=ttyS0 rdinit=/init melody.os=auto";
#endif
        size_t n = 0;
        while (def_cmd[n] != '\0') n++;
        copy_ascii_to_u16(def_cmd, n, cfg->Cmdline, MAX_CMDLINE_CHARS, 0);
    }

    status = try_boot_entry(ImageHandle, SystemTable, root, esp_dp, cfg->KernelPath, cfg->InitrdPath, cfg->Cmdline);
    if (EFI_IS_ERROR(status) && cfg->FallbackKernelPath[0] != 0) {
        print_ascii(SystemTable, "[melody_boot] Primary boot failed; trying fallback entry...\n");
        const CHAR16 *fb_initrd = cfg->FallbackInitrdPath[0] != 0 ? cfg->FallbackInitrdPath : cfg->InitrdPath;
        const CHAR16 *fb_cmd = cfg->FallbackCmdline[0] != 0 ? cfg->FallbackCmdline : cfg->Cmdline;
        status = try_boot_entry(ImageHandle, SystemTable, root, esp_dp, cfg->FallbackKernelPath, fb_initrd, fb_cmd);
    }

    bs->FreePool(cfg);
    root->Close(root);
    return status;
}
