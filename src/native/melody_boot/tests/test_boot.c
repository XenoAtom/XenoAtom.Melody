/*
 * Copyright (c) Alexandre Mutel. All rights reserved.
 * Licensed under the BSD-Clause 2 license.
 * See license.txt file in the project root for full license information.
 */

/* Exercise the actual freestanding implementation with a host-native executable. */
#define memcpy melody_memcpy
#define memset melody_memset
#include "../melody_boot.c"

#define CHECK(test) do { if (!(test)) return __LINE__; } while (0)
#define PARSE(input) parse_boot_config((const uint8_t *)(input), sizeof(input) - 1, &cfg)
#define ENTRY "kernel=/k\ninitrd=/i\n"

int main(void) {
    MELODY_BOOT_CONFIG cfg;
    CHECK(PARSE(" # comment\r\n\tkernel = /melody/vmlinuz \r\ninitrd=/i\n"
                "kernel.fallback=\\old\\kernel\ncmdline=foo=42 \t") == EFI_SUCCESS);
    CHECK(cfg.KernelPath[0] == '\\' && str16_len(cfg.KernelPath) == 15);
    CHECK(cfg.FallbackKernelPath[4] == '\\' && str16_len(cfg.Cmdline) == 6);
    CHECK(PARSE("kernel=/k\n") == EFI_INVALID_PARAMETER);
    CHECK(PARSE("kernel=/k\ninitrd= \r\n") == EFI_INVALID_PARAMETER);
    CHECK(PARSE(ENTRY "cmdline=x\0y") == EFI_INVALID_PARAMETER);
    CHECK(PARSE(ENTRY "cmdline=\xc3\xa9") == EFI_INVALID_PARAMETER);
    CHECK(PARSE(ENTRY "kernel=/duplicate") == EFI_INVALID_PARAMETER);
    CHECK(PARSE(ENTRY "initrd.fallback=/i") == EFI_INVALID_PARAMETER);
    CHECK(PARSE(ENTRY "kernel.fallback=/../kernel") == EFI_INVALID_PARAMETER);
    CHECK(PARSE(ENTRY "kernel.fallback=\\old\\..\\kernel") == EFI_INVALID_PARAMETER);
    CHECK(PARSE("kernel=relative\ninitrd=/i") == EFI_INVALID_PARAMETER);
    CHECK(PARSE("kernel=/a//b\ninitrd=/i") == EFI_INVALID_PARAMETER);
    CHECK(PARSE(ENTRY "cmdline=a\rb") == EFI_INVALID_PARAMETER);

    static const char prefix[] = ENTRY "cmdline=";
    char line[sizeof(prefix) - 1 + MAX_CMDLINE_CHARS];
    memcpy(line, prefix, sizeof(prefix) - 1);
    memset(line + sizeof(prefix) - 1, 'a', MAX_CMDLINE_CHARS);
    CHECK(parse_boot_config((uint8_t *)line, sizeof(line) - 1, &cfg) == EFI_SUCCESS);
    CHECK(parse_boot_config((uint8_t *)line, sizeof(line), &cfg) == EFI_INVALID_PARAMETER);
    CHECK(parse_boot_config((uint8_t *)line, MAX_CONFIG_BYTES + 1, &cfg) == EFI_INVALID_PARAMETER);

    uint8_t bytes[] = { 1, 2, 3 };
    uint8_t dst[sizeof(bytes)] = {0};
    MELODY_INITRD_LOADER loader = { { melody_initrd_load_file }, bytes, sizeof(bytes) };
    EFI_DEVICE_PATH_PROTOCOL end = gLinuxInitrdDevicePath.End;
    UINTN size = 0;
    CHECK(loader.Protocol.LoadFile(&loader.Protocol, &end, 1, &size, NULL) == EFI_UNSUPPORTED);
    CHECK(loader.Protocol.LoadFile(&loader.Protocol, NULL, 0, &size, NULL) == EFI_INVALID_PARAMETER);
    CHECK(loader.Protocol.LoadFile(&loader.Protocol, &end, 0, &size, NULL) == EFI_BUFFER_TOO_SMALL);
    CHECK(size == sizeof(bytes));
    size--;
    CHECK(loader.Protocol.LoadFile(&loader.Protocol, &end, 0, &size, dst) == EFI_BUFFER_TOO_SMALL);
    CHECK(size == sizeof(bytes) && dst[0] == 0);
    CHECK(loader.Protocol.LoadFile(&loader.Protocol, &end, 0, &size, dst) == EFI_SUCCESS);
    CHECK(dst[0] == 1 && dst[2] == 3);
    end.Length++;
    CHECK(loader.Protocol.LoadFile(&loader.Protocol, &end, 0, &size, dst) == EFI_NOT_FOUND);
    return 0;
}
