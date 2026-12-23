/*
 * Copyright (c) Alexandre Mutel. All rights reserved.
 * Licensed under the BSD-Clause 2 license.
 * See license.txt file in the project root for full license information.
 */

/* Exercise the actual freestanding implementation with a host-native executable and a fake firmware. */
#define memcpy melody_memcpy
#define memset melody_memset
#include "../melody_boot.c"

#define CHECK(test) do { if (!(test)) return __LINE__; } while (0)
#define CHECK_THAT(call) do { int line = (call); if (line) return line; } while (0)

/* ---- The fake firmware: one ESP with a few files, one variable, and kernels that return at once. ---- */

#define ESP_GUID "\x33\x22\x11\x00\x55\x44\x77\x66\x88\x99\xaa\xbb\xcc\xdd\xee\xff"
#define ESP_TEXT "00112233-4455-6677-8899-aabbccddeeff"
#define MAX_FILES 8
#define MAX_STARTS 4

typedef struct {
    EFI_FILE_PROTOCOL protocol;
    const CHAR16 *path;
    const char *data;
    size_t size;
    size_t position;
} FAKE_FILE;

static struct {
    FAKE_FILE files[MAX_FILES];
    size_t file_count;

    uint8_t order[1 + 16];
    int has_order;
    int delete_fails;       /* SetVariable answers with an error. */
    int delete_does_nothing; /* SetVariable answers with success. */

    char starts[MAX_STARTS][MAX_CMDLINE_CHARS];
    int order_at_start[MAX_STARTS];
    int start_count;

    const uint8_t *kernel;
    int open_files, pools, protocols, images;
    int timeout;
} fake;

static EFI_LOADED_IMAGE_PROTOCOL fake_loader_image, fake_kernel_image;
static struct {
    HARDDRIVE_DEVICE_PATH disk;
    EFI_DEVICE_PATH_PROTOCOL end;
} __attribute__((packed)) fake_esp_path;

static int same_text(const CHAR16 *a, const CHAR16 *b) {
    while (*a && *a == *b) a++, b++;
    return *a == *b;
}

static EFI_STATUS EFIAPI fake_close(EFI_FILE_PROTOCOL *This) {
    (void)This;
    fake.open_files--;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI fake_read(EFI_FILE_PROTOCOL *This, UINTN *size, void *buffer) {
    FAKE_FILE *file = (FAKE_FILE *)This;
    if (*size > file->size - file->position) *size = file->size - file->position;
    memcpy(buffer, file->data + file->position, *size);
    file->position += *size;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI fake_get_info(EFI_FILE_PROTOCOL *This, const EFI_GUID *type, UINTN *size, void *buffer) {
    (void)type;
    EFI_FILE_INFO *info = (EFI_FILE_INFO *)buffer;
    memset(info, 0, sizeof(*info));
    info->Size = *size = offsetof(EFI_FILE_INFO, FileName) + sizeof(CHAR16);
    info->FileSize = ((FAKE_FILE *)This)->size;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI fake_open(EFI_FILE_PROTOCOL *This, EFI_FILE_PROTOCOL **file, const CHAR16 *name, uint64_t mode, uint64_t attributes) {
    (void)This; (void)mode; (void)attributes;
    for (size_t i = 0; i < fake.file_count; i++) {
        if (!same_text(fake.files[i].path, name)) continue;
        fake.files[i].position = 0;
        fake.open_files++;
        *file = &fake.files[i].protocol;
        return EFI_SUCCESS;
    }
    return EFI_NOT_FOUND;
}

static EFI_FILE_PROTOCOL fake_root = { .Open = fake_open, .Close = fake_close };

static EFI_STATUS EFIAPI fake_open_volume(EFI_SIMPLE_FILE_SYSTEM_PROTOCOL *This, EFI_FILE_PROTOCOL **root) {
    (void)This;
    fake.open_files++;
    *root = &fake_root;
    return EFI_SUCCESS;
}

static EFI_SIMPLE_FILE_SYSTEM_PROTOCOL fake_volume = { .OpenVolume = fake_open_volume };

/* A pool that is never reused is enough for one start, and finds what is not freed. */
static uint8_t fake_memory[1 << 20];
static size_t fake_memory_used;

static EFI_STATUS EFIAPI fake_allocate(uint32_t type, UINTN size, void **buffer) {
    (void)type;
    if (size > sizeof(fake_memory) - fake_memory_used) return EFI_LOAD_ERROR;
    *buffer = fake_memory + fake_memory_used;
    fake_memory_used += (size + 15) & ~(size_t)15;
    fake.pools++;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI fake_free(void *buffer) {
    (void)buffer;
    fake.pools--;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI fake_install(EFI_HANDLE *handle, const EFI_GUID *protocol, uint32_t type, void *data) {
    (void)protocol; (void)type; (void)data;
    *handle = &fake;
    fake.protocols++;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI fake_uninstall(EFI_HANDLE handle, const EFI_GUID *protocol, void *data) {
    (void)handle; (void)protocol; (void)data;
    fake.protocols--;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI fake_handle_protocol(EFI_HANDLE handle, const EFI_GUID *protocol, void **data) {
    if (protocol == &gEfiLoadedImageProtocolGuid) *data = handle == &fake_kernel_image ? &fake_kernel_image : &fake_loader_image;
    else if (protocol == &gEfiDevicePathProtocolGuid) *data = &fake_esp_path;
    else *data = &fake_volume;
    return EFI_SUCCESS;
}

/* The kernels "damaged" are refused. */
static EFI_STATUS EFIAPI fake_load_image(BOOLEAN policy, EFI_HANDLE parent, EFI_DEVICE_PATH_PROTOCOL *path, void *data, UINTN size, EFI_HANDLE *image) {
    (void)policy; (void)parent; (void)path; (void)size;
    fake.kernel = (const uint8_t *)data;
    if (fake.kernel[0] == 'd') return EFI_LOAD_ERROR;
    fake.images++;
    *image = &fake_kernel_image;
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI fake_unload_image(EFI_HANDLE image) {
    (void)image;
    fake.images--;
    return EFI_SUCCESS;
}

/* Keeps the command line, and returns like a kernel that refuses the machine and has stopped the timer. */
static EFI_STATUS EFIAPI fake_start_image(EFI_HANDLE image, UINTN *exit_size, CHAR16 **exit_data) {
    (void)image; (void)exit_size; (void)exit_data;
    fake.images--;
    if (fake.start_count == MAX_STARTS) return EFI_LOAD_ERROR;
    const CHAR16 *cmdline = (const CHAR16 *)fake_kernel_image.LoadOptions;
    for (size_t i = 0; i < fake_kernel_image.LoadOptionsSize / sizeof(CHAR16); i++)
        fake.starts[fake.start_count][i] = (char)cmdline[i];

    /* The kernel asks for the size first. */
    UINTN size = 0;
    EFI_DEVICE_PATH_PROTOCOL end = gLinuxInitrdDevicePath.End;
    if (fake.protocols != 2 ||
        gInitrdLoader.Protocol.LoadFile(&gInitrdLoader.Protocol, &end, 0, &size, NULL) != EFI_BUFFER_TOO_SMALL ||
        size != sizeof("initramfs") - 1 || !fake.timeout) fake.starts[fake.start_count][0] = '!';
    fake.timeout = 0;
    fake.order_at_start[fake.start_count++] = fake.has_order;
    return EFI_UNSUPPORTED;
}

static EFI_STATUS EFIAPI fake_set_timeout(UINTN seconds, uint64_t code, UINTN size, CHAR16 *data) {
    (void)code; (void)size; (void)data;
    fake.timeout = (int)seconds;
    return EFI_SUCCESS;
}

static int is_boot_once(const CHAR16 *name, const EFI_GUID *vendor) {
    return same_text(name, L"MelodyBootOnce") && vendor->Data1 == 0x6d656c6f && vendor->Data2 == 0x6479 && vendor->Data3 == 0x4f53 &&
           vendor->Data4[0] == 0x9b && vendor->Data4[1] == 0x1e && vendor->Data4[2] == 0x5a && vendor->Data4[7] == 0x01;
}

static EFI_STATUS EFIAPI fake_get_variable(const CHAR16 *name, const EFI_GUID *vendor, uint32_t *attributes, UINTN *size, void *data) {
    if (!fake.has_order || !is_boot_once(name, vendor)) return EFI_NOT_FOUND;
    if (*size < sizeof(fake.order)) return EFI_BUFFER_TOO_SMALL;
    *attributes = 7;
    *size = sizeof(fake.order);
    memcpy(data, fake.order, sizeof(fake.order));
    return EFI_SUCCESS;
}

static EFI_STATUS EFIAPI fake_set_variable(const CHAR16 *name, const EFI_GUID *vendor, uint32_t attributes, UINTN size, const void *data) {
    if (!is_boot_once(name, vendor) || attributes != 7 || size || data || fake.delete_fails) return EFI_UNSUPPORTED;
    if (!fake.delete_does_nothing) fake.has_order = 0;
    return EFI_SUCCESS;
}

static EFI_BOOT_SERVICES fake_boot_services = {
    .AllocatePool = fake_allocate,
    .FreePool = fake_free,
    .InstallProtocolInterface = fake_install,
    .UninstallProtocolInterface = fake_uninstall,
    .HandleProtocol = fake_handle_protocol,
    .LoadImage = fake_load_image,
    .StartImage = fake_start_image,
    .UnloadImage = fake_unload_image,
    .SetWatchdogTimer = fake_set_timeout,
};
static EFI_RUNTIME_SERVICES fake_runtime_services = { .GetVariable = fake_get_variable, .SetVariable = fake_set_variable };
static EFI_SYSTEM_TABLE fake_system = { .RuntimeServices = &fake_runtime_services, .BootServices = &fake_boot_services };

static void add_file(const CHAR16 *path, const char *data, size_t size) {
    FAKE_FILE *file = &fake.files[fake.file_count++];
    file->protocol.Close = fake_close;
    file->protocol.Read = fake_read;
    file->protocol.GetInfo = fake_get_info;
    file->path = path;
    file->data = data;
    file->size = size;
}

#define ADD(path, text) add_file(path, text, sizeof(text) - 1)

/* A disk whose copies are in order, without the file "default". */
static void new_disk(void) {
    memset(&fake, 0, sizeof(fake));
    fake_memory_used = 0;
    memset(&fake_esp_path, 0, sizeof(fake_esp_path));
    fake_esp_path.disk.Header = (EFI_DEVICE_PATH_PROTOCOL){ 0x04, 0x01, sizeof(HARDDRIVE_DEVICE_PATH) };
    memcpy(fake_esp_path.disk.Signature, ESP_GUID, 16);
    fake_esp_path.disk.PartitionFormat = 2;
    fake_esp_path.disk.SignatureType = 2;
    fake_esp_path.end = gLinuxInitrdDevicePath.End;
}

static void add_a(void) { ADD(L"\\melody\\a\\boot.cfg", "kernel=/melody/a/vmlinuz\ninitrd=/melody/i\ncmdline=from-a\n"); ADD(L"\\melody\\a\\vmlinuz", "ok"); }
static void add_b(void) { ADD(L"\\melody\\b\\boot.cfg", "kernel=/melody/b/vmlinuz\ninitrd=/melody/i\ncmdline=from-b\n"); ADD(L"\\melody\\b\\vmlinuz", "ok"); }

static void new_disk_with_both(void) {
    new_disk();
    ADD(L"\\melody\\i", "initramfs");
    add_a();
    add_b();
}

static void order(char letter, const char *guid) {
    fake.order[0] = (uint8_t)letter;
    memcpy(fake.order + 1, guid, 16);
    fake.has_order = 1;
}

static int starts_with(int index, const char *expected) {
    if (index >= fake.start_count) return 0;
    const char *actual = fake.starts[index];
    while (*actual && *actual == *expected) actual++, expected++;
    return *actual == *expected;
}

/* Runs the loader. Every kernel returns, so it goes through all that it would try. NULL: no such start. */
static int run(const char *first, const char *second, const char *third) {
    CHECK(EFI_IS_ERROR(EfiMain(&fake_loader_image, &fake_system)));
    const char *expected[] = { first, second, third };
    for (int i = 0; i < 3; i++) {
        if (expected[i]) CHECK(starts_with(i, expected[i]));
        else CHECK(fake.start_count <= i);
    }
    CHECK(!fake.open_files && !fake.pools && !fake.protocols && !fake.images);
    return 0;
}

#define ARGS(copy, why) "from-" copy " melody.esp=" ESP_TEXT " melody.copy=" why

static int test_choice(void) {
    /* "default" is missing, empty or wrong: A, then B. */
    new_disk_with_both();
    CHECK_THAT(run(ARGS("a", "A"), ARGS("b", "B,only"), NULL));
    new_disk_with_both();
    ADD(L"\\melody\\default", "");
    CHECK_THAT(run(ARGS("a", "A"), ARGS("b", "B,only"), NULL));
    new_disk_with_both();
    ADD(L"\\melody\\default", "X");
    CHECK_THAT(run(ARGS("a", "A"), ARGS("b", "B,only"), NULL));

    /* "default" is B, with the rest of its sector. */
    new_disk_with_both();
    ADD(L"\\melody\\default", "B\n\0\0\0");
    CHECK_THAT(run(ARGS("b", "B"), ARGS("a", "A,only"), NULL));

    /* The default does not exist, or has a damaged file. */
    new_disk();
    ADD(L"\\melody\\i", "initramfs");
    add_a();
    ADD(L"\\melody\\default", "B");
    CHECK_THAT(run(ARGS("a", "A,only"), NULL, NULL));
    new_disk();
    ADD(L"\\melody\\i", "initramfs");
    add_a();
    ADD(L"\\melody\\b\\boot.cfg", "kernel=/melody/b/vmlinuz\n"); /* cut */
    ADD(L"\\melody\\default", "B");
    CHECK_THAT(run(ARGS("a", "A,only"), NULL, NULL));
    new_disk();
    add_a();
    CHECK_THAT(run(NULL, NULL, NULL)); /* no initramfs */
    return 0;
}

static int test_boot_once(void) {
    /* The variable is gone before the start. */
    new_disk_with_both();
    order('B', ESP_GUID);
    CHECK_THAT(run(ARGS("b", "B,trial"), ARGS("a", "A,fallback"), ARGS("b", "B,only")));
    CHECK(!fake.order_at_start[0] && !fake.has_order);

    new_disk_with_both();
    ADD(L"\\melody\\default", "B");
    order('A', ESP_GUID);
    CHECK_THAT(run(ARGS("a", "A,trial"), ARGS("b", "B,fallback"), ARGS("a", "A,only")));

    /* An order for the default, or for a copy that does not exist, changes nothing. */
    new_disk_with_both();
    order('A', ESP_GUID);
    CHECK_THAT(run(ARGS("a", "A"), ARGS("b", "B,only"), NULL));
    CHECK(!fake.has_order);
    new_disk_with_both();
    order('C', ESP_GUID);
    CHECK_THAT(run(ARGS("a", "A"), ARGS("b", "B,only"), NULL));
    CHECK(!fake.has_order);

    /* The order for another disk stays. */
    new_disk_with_both();
    order('B', "another disk....");
    CHECK_THAT(run(ARGS("a", "A"), ARGS("b", "B,only"), NULL));
    CHECK(fake.has_order);

    /* An order that cannot be deleted does not count, also when the firmware does not say so. */
    new_disk_with_both();
    order('B', ESP_GUID);
    fake.delete_fails = 1;
    CHECK_THAT(run(ARGS("a", "A"), ARGS("b", "B,only"), NULL));
    new_disk_with_both();
    order('B', ESP_GUID);
    fake.delete_does_nothing = 1;
    CHECK_THAT(run(ARGS("a", "A"), ARGS("b", "B,only"), NULL));

    /* The ordered copy has a damaged kernel, or no file at all. */
    new_disk();
    ADD(L"\\melody\\i", "initramfs");
    add_a();
    ADD(L"\\melody\\b\\boot.cfg", "kernel=/melody/b/vmlinuz\ninitrd=/melody/i\ncmdline=from-b\n");
    ADD(L"\\melody\\b\\vmlinuz", "damaged");
    order('B', ESP_GUID);
    CHECK_THAT(run(ARGS("a", "A,fallback"), NULL, NULL));
    new_disk();
    ADD(L"\\melody\\i", "initramfs");
    add_a();
    order('B', ESP_GUID);
    CHECK_THAT(run(ARGS("a", "A,fallback"), NULL, NULL));
    return 0;
}

static int test_machine(void) {
    new_disk_with_both();
    ADD(L"\\melody\\machine.cfg", "cmdline=console=tty0 quiet\r\n");
    CHECK_THAT(run("from-a console=tty0 quiet melody.esp=" ESP_TEXT " melody.copy=A",
                   "from-b console=tty0 quiet melody.esp=" ESP_TEXT " melody.copy=B,only", NULL));

    /* A damaged file does not keep the machine from starting. An open quote would hide what comes after it. */
    new_disk_with_both();
    ADD(L"\\melody\\machine.cfg", "cmdline=\x01");
    CHECK_THAT(run(ARGS("a", "A"), ARGS("b", "B,only"), NULL));
    new_disk_with_both();
    ADD(L"\\melody\\machine.cfg", "cmdline=a=\"b c");
    CHECK_THAT(run(ARGS("a", "A"), ARGS("b", "B,only"), NULL));

    /* Neither does one that is too long, whatever the end of the command line says: "fallback" is the longest. */
    static char machine[8 + MAX_CMDLINE_CHARS];
    const size_t fits = MAX_CMDLINE_CHARS - 1 - (sizeof(ARGS("a", "A,fallback")) - 1) - 1;
    memcpy(machine, "cmdline=", 8);
    memset(machine + 8, 'm', MAX_CMDLINE_CHARS);
    new_disk_with_both();
    order('B', ESP_GUID);
    add_file(L"\\melody\\machine.cfg", machine, 8 + fits);
    CHECK(EFI_IS_ERROR(EfiMain(&fake_loader_image, &fake_system)));
    CHECK(fake.start_count == 3 && fake.starts[0][7] == 'm' && fake.starts[2][7] == 'm');
    CHECK(fake.starts[1][MAX_CMDLINE_CHARS - 2] == 'k' && !fake.starts[1][MAX_CMDLINE_CHARS - 1]);
    new_disk_with_both();
    order('B', ESP_GUID);
    add_file(L"\\melody\\machine.cfg", machine, 8 + fits + 1);
    CHECK_THAT(run(ARGS("b", "B,trial"), ARGS("a", "A,fallback"), ARGS("b", "B,only")));
    new_disk_with_both();
    add_file(L"\\melody\\machine.cfg", machine, sizeof(machine));
    CHECK_THAT(run(ARGS("a", "A"), ARGS("b", "B,only"), NULL));

    /* Without the GUID of the partition, PID 1 could not find the disk. */
    new_disk_with_both();
    fake_esp_path.disk.SignatureType = 1;
    CHECK(EfiMain(&fake_loader_image, &fake_system) == EFI_UNSUPPORTED);
    CHECK(!fake.start_count && !fake.open_files && !fake.pools && !fake.protocols);
    new_disk_with_both();
    fake_esp_path.disk.Header.Length = 2;
    CHECK(EfiMain(&fake_loader_image, &fake_system) == EFI_UNSUPPORTED);
    CHECK(!fake.start_count);
    return 0;
}

/* ---- The parts ---- */

#define PARSE(input) parse_boot_config((const uint8_t *)(input), sizeof(input) - 1, &cfg)
#define ENTRY "kernel=/k\ninitrd=/i\n"

static int test_config(void) {
    static MELODY_BOOT_CONFIG cfg;
    CHECK(PARSE(" # comment\r\n\tkernel = /melody/vmlinuz \r\ninitrd=\\old\\initrd\n"
                "cmdline=foo=42 \t") == EFI_SUCCESS);
    CHECK(cfg.KernelPath[0] == '\\' && str16_len(cfg.KernelPath) == 15);
    CHECK(cfg.InitrdPath[4] == '\\' && str16_len(cfg.Cmdline) == 6);
    CHECK(PARSE("cmdline=x\n") == EFI_SUCCESS && !cfg.KernelPath[0] && !cfg.InitrdPath[0]);
    CHECK(PARSE("kernel=/k\ninitrd= \r\n") == EFI_INVALID_PARAMETER);
    CHECK(PARSE(ENTRY "cmdline=x\0y") == EFI_INVALID_PARAMETER);
    CHECK(PARSE(ENTRY "cmdline=\xc3\xa9") == EFI_INVALID_PARAMETER);
    CHECK(PARSE(ENTRY "kernel=/duplicate") == EFI_INVALID_PARAMETER);
    CHECK(PARSE(ENTRY "kernel.fallback=/k") == EFI_INVALID_PARAMETER);
    CHECK(PARSE("kernel=/../kernel") == EFI_INVALID_PARAMETER);
    CHECK(PARSE("kernel=\\old\\..\\kernel") == EFI_INVALID_PARAMETER);
    CHECK(PARSE("kernel=relative\ninitrd=/i") == EFI_INVALID_PARAMETER);
    CHECK(PARSE("kernel=/a//b\ninitrd=/i") == EFI_INVALID_PARAMETER);
    CHECK(PARSE(ENTRY "cmdline=a\rb") == EFI_INVALID_PARAMETER);
    CHECK(PARSE(ENTRY "cmdline=a=\"b c\" d=\"\"") == EFI_SUCCESS);
    CHECK(PARSE(ENTRY "cmdline=a=\"b c\" d=\"") == EFI_INVALID_PARAMETER);
    CHECK(PARSE("\0\0\0\0\0\0\0\0\0\ninitrd=/i\ncmdline=x") == EFI_INVALID_PARAMETER); /* SystemCopies writes zeros over the start. */

    /* SystemDiskLayout.MaxCommandLineLength. */
    static const char prefix[] = ENTRY "cmdline=";
    static char line[sizeof(prefix) - 1 + 1976 + 1];
    memcpy(line, prefix, sizeof(prefix) - 1);
    memset(line + sizeof(prefix) - 1, 'a', 1976 + 1);
    CHECK(parse_boot_config((uint8_t *)line, sizeof(line) - 1, &cfg) == EFI_SUCCESS);
    CHECK(parse_boot_config((uint8_t *)line, sizeof(line), &cfg) == EFI_INVALID_PARAMETER);
    CHECK(parse_boot_config((uint8_t *)line, MAX_CONFIG_BYTES + 1, &cfg) == EFI_INVALID_PARAMETER);
    return 0;
}

static int test_initrd(void) {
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

int main(void) {
    CHECK_THAT(test_config());
    CHECK_THAT(test_initrd());
    CHECK_THAT(test_choice());
    CHECK_THAT(test_boot_once());
    CHECK_THAT(test_machine());
    return 0;
}
