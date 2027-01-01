#include <windows.h>
#include <cstddef>
#include <cstring>
#include <map>
#include <vector>

// Native layouts of ndisapi 3.8.4, include/Common.h. These are declared here
// instead of generated from the C# structures, so a difference fails the tests.
namespace {
#pragma pack(push, 1)
struct IP_ADDRESS_V4 { DWORD type; DWORD first; DWORD second; };
struct IP_ADDRESS_V6 { DWORD type; BYTE first[16]; BYTE second[16]; };
struct IP_V4_FILTER { DWORD valid; IP_ADDRESS_V4 source; IP_ADDRESS_V4 destination; BYTE protocol; BYTE padding[3]; };
struct IP_V6_FILTER { DWORD valid; IP_ADDRESS_V6 source; IP_ADDRESS_V6 destination; BYTE protocol; BYTE padding[3]; };
struct ETH_802_3_FILTER { DWORD valid; BYTE source[6]; BYTE destination[6]; WORD protocol; WORD padding; };
struct TCPUDP_FILTER { DWORD valid; WORD source[2]; WORD destination[2]; BYTE flags; BYTE padding[3]; };
struct ICMP_FILTER { DWORD valid; BYTE type[2]; BYTE code[2]; };
struct STATIC_FILTER
{
    ULONGLONG adapter;
    DWORD direction;
    DWORD action;
    DWORD valid;
    DWORD last_reset;
    ULONGLONG packets_in, bytes_in, packets_out, bytes_out;
    struct { DWORD selector; ETH_802_3_FILTER ethernet; } data_link;
    struct { DWORD selector; union { IP_V4_FILTER ipv4; IP_V6_FILTER ipv6; }; } network;
    struct { DWORD selector; union { TCPUDP_FILTER tcpudp; ICMP_FILTER icmp; }; } transport;
    ULONGLONG process_id;
    ULONGLONG unique_filter_id;
    ULONGLONG reserved[4];
};
struct STATIC_FILTER_TABLE { DWORD size; DWORD padding; STATIC_FILTER filters[1]; };
struct PACKET_OID_DATA { HANDLE adapter; DWORD oid; DWORD length; BYTE data[1]; };
struct ADAPTER_MODE { HANDLE adapter; DWORD flags; };
struct TCP_ADAPTER_LIST { DWORD count; BYTE names[32][256]; HANDLE handles[32]; DWORD mediums[32]; BYTE addresses[32][6]; WORD mtus[32]; };
struct ETH_M_REQUEST { HANDLE adapter; unsigned number; unsigned success; void* packets[1]; };
#pragma pack(pop)

std::vector<STATIC_FILTER> filters;
std::vector<BYTE> oid_data;
std::vector<void*> to_adapter, to_mstcp;
std::vector<void*> sections;
std::map<void*, DWORD> section_sizes;
std::map<const char*, HANDLE> events;
int largest_batch = 0;
int failing_section = -1;
int open_handles = 0;
int sends = 0;
int failing_send = -1;
HANDLE paused = nullptr, resume = nullptr;
bool pause_table_size = false;
const void* last_buffer = nullptr;
bool freed_registered_section = false;
const char ansi_name[] = "Ethernet \xE4";

bool is_zeroed(const void* section, DWORD size)
{
    for (DWORD i = 0; i < size; ++i)
        if (static_cast<const BYTE*>(section)[i])
            return false;
    return true;
}

// Compares the size as well, as the address of a freed section can be reused for something else.
bool is_allocated(void* section)
{
    return HeapValidate(GetProcessHeap(), 0, section) && HeapSize(GetProcessHeap(), 0, section) == section_sizes[section];
}

BOOL register_section(void* section, DWORD size)
{
    if (static_cast<int>(sections.size()) == failing_section || !is_zeroed(section, size))
    {
        SetLastError(ERROR_NOACCESS);
        return FALSE;
    }
    sections.push_back(section);
    section_sizes[section] = size;
    return TRUE;
}

BOOL set_event(const char* name, HANDLE event)
{
    if (event)
        events[name] = event;
    else
        events.erase(name);
    return TRUE;
}

// Blocks the next call once TestPause is set, until the test resumes it. Keeps the buffer of the call for the test.
void pause(const void* buffer = nullptr)
{
    last_buffer = buffer;
    if (!paused)
        return;
    HANDLE event = paused;
    paused = nullptr;
    SetEvent(event);
    WaitForSingleObject(resume, 10000);
}

BOOL send_result()
{
    if (sends++ != failing_send)
        return TRUE;
    SetLastError(ERROR_NOT_READY);
    return FALSE;
}

BOOL send(std::vector<void*>& target, const ETH_M_REQUEST* request)
{
    if (static_cast<int>(request->number) > largest_batch)
        largest_batch = static_cast<int>(request->number);
    target.insert(target.end(), request->packets, request->packets + request->number);
    return send_result();
}
}

#define EXPORT(type) extern "C" __declspec(dllexport) type __stdcall

EXPORT(void) TestReset()
{
    filters.clear();
    oid_data.clear();
    to_adapter.clear();
    to_mstcp.clear();
    sections.clear();
    section_sizes.clear();
    events.clear();
    largest_batch = 0;
    failing_section = -1;
    open_handles = 0;
    sends = 0;
    paused = nullptr;
    pause_table_size = false;
    failing_send = -1;
    freed_registered_section = false;
}

EXPORT(int) TestLayout(int index)
{
    const size_t values[] = {
        sizeof(STATIC_FILTER), offsetof(STATIC_FILTER_TABLE, filters),
        offsetof(STATIC_FILTER, data_link), offsetof(STATIC_FILTER, network), offsetof(STATIC_FILTER, transport),
        offsetof(STATIC_FILTER, process_id), offsetof(STATIC_FILTER, unique_filter_id), sizeof(ICMP_FILTER)
    };
    return static_cast<int>(values[index]);
}

EXPORT(ULONGLONG) TestFilterId(int index) { return filters[index].unique_filter_id; }
EXPORT(DWORD) TestFilterDestination(int index) { return filters[index].network.ipv4.destination.first; }
EXPORT(DWORD) TestFilterIcmp(int index) { DWORD value; std::memcpy(&value, filters[index].transport.icmp.type, 4); return value; }
EXPORT(int) TestOidData(BYTE* data) { std::memcpy(data, oid_data.data(), oid_data.size()); return static_cast<int>(oid_data.size()); }
EXPORT(int) TestAdapterPackets() { return static_cast<int>(to_adapter.size()); }
EXPORT(int) TestMstcpPackets() { return static_cast<int>(to_mstcp.size()); }
EXPORT(int) TestLargestBatch() { return largest_batch; }
EXPORT(int) TestSections() { return static_cast<int>(sections.size()); }
EXPORT(int) TestEvents() { return static_cast<int>(events.size()); }
EXPORT(void) TestFailSection(int index) { failing_section = index; }
EXPORT(BOOL) TestFreedRegisteredSection() { return freed_registered_section; }

EXPORT(void) TestFailSend(int index) { failing_send = index; }
EXPORT(void) TestPause(HANDLE paused_event, HANDLE resume_event) { resume = resume_event; paused = paused_event; }
EXPORT(void) TestPauseTableSize() { pause_table_size = true; }
EXPORT(const void*) TestLastBuffer() { return last_buffer; }
EXPORT(int) TestOpenHandles() { return open_handles; }
EXPORT(BOOL) TestIsAllocated(void* section) { return is_allocated(section); }

EXPORT(HANDLE) OpenFilterDriver(const void*)
{
    pause();
    ++open_handles;
    return reinterpret_cast<HANDLE>(0x1234);
}

EXPORT(void) CloseFilterDriver(HANDLE)
{
    --open_handles;
    // The driver writes to the registered sections up to this point.
    for (size_t i = 0; i < sections.size(); ++i)
        if (!is_allocated(sections[i]))
            freed_registered_section = true;
    sections.clear();
    // The real driver keeps the events while any other handle is open.
    events.clear();
}

EXPORT(DWORD) GetDriverVersion(HANDLE)
{
    pause();
    return 0x08043000;
}

EXPORT(BOOL) SetPacketFilterTable(HANDLE, const STATIC_FILTER_TABLE* table)
{
    pause(table);
    filters.assign(table->filters, table->filters + table->size);
    return TRUE;
}

EXPORT(BOOL) GetPacketFilterTableSize(HANDLE, DWORD* size)
{
    // Only on request, as the other tests pause the call with the table.
    if (pause_table_size)
        pause();
    *size = static_cast<DWORD>(filters.size());
    return TRUE;
}

EXPORT(BOOL) GetPacketFilterTable(HANDLE, STATIC_FILTER_TABLE* table)
{
    pause(table);
    if (table->size < filters.size())
    {
        SetLastError(ERROR_GEN_FAILURE);
        return FALSE;
    }
    table->size = static_cast<DWORD>(filters.size());
    std::memcpy(table->filters, filters.data(), filters.size() * sizeof(STATIC_FILTER));
    return TRUE;
}

EXPORT(BOOL) GetPacketFilterTableResetStats(HANDLE handle, STATIC_FILTER_TABLE* table)
{
    if (!GetPacketFilterTable(handle, table))
        return FALSE;
    for (size_t i = 0; i < filters.size(); ++i)
        filters[i].packets_in = filters[i].bytes_in = filters[i].packets_out = filters[i].bytes_out = 0;
    return TRUE;
}

EXPORT(BOOL) AddStaticFilterFront(HANDLE, const STATIC_FILTER* filter) { filters.insert(filters.begin(), *filter); return TRUE; }
EXPORT(BOOL) AddStaticFilterBack(HANDLE, const STATIC_FILTER* filter) { filters.push_back(*filter); return TRUE; }

EXPORT(BOOL) InsertStaticFilter(HANDLE, const STATIC_FILTER* filter, unsigned long position)
{
    filters.insert(filters.begin() + position, *filter);
    return TRUE;
}

EXPORT(BOOL) RemoveStaticFilter(HANDLE, DWORD index)
{
    filters.erase(filters.begin() + index);
    return TRUE;
}

EXPORT(BOOL) DeleteStaticFilterById(HANDLE, ULARGE_INTEGER id)
{
    for (size_t i = 0; i < filters.size(); ++i)
    {
        if (filters[i].unique_filter_id == id.QuadPart)
        {
            filters.erase(filters.begin() + i);
            return TRUE;
        }
    }
    SetLastError(ERROR_NOT_FOUND);
    return FALSE;
}

EXPORT(BOOL) GetTcpipBoundAdaptersInfo(HANDLE, TCP_ADAPTER_LIST* adapters)
{
    std::memset(adapters, 0, sizeof(*adapters));
    adapters->count = 3;
    for (DWORD i = 0; i < adapters->count; ++i)
        adapters->handles[i] = reinterpret_cast<HANDLE>(static_cast<ULONG_PTR>(i + 1));
    return TRUE;
}

// Only the second adapter is in another mode.
EXPORT(BOOL) GetAdapterMode(HANDLE, ADAPTER_MODE* mode)
{
    mode->flags = mode->adapter == reinterpret_cast<HANDLE>(2) ? 3 : 0;
    return TRUE;
}

// A query fills the whole offered length, as a driver is allowed to.
EXPORT(BOOL) NdisrdRequest(HANDLE, PACKET_OID_DATA* request, BOOL set)
{
    if (set)
        oid_data.assign(request->data, request->data + request->length);
    else
        std::memset(request->data, 0xAB, request->length);
    return TRUE;
}

EXPORT(BOOL) SendPacketsToAdapter(HANDLE, const ETH_M_REQUEST* request) { return send(to_adapter, request); }
EXPORT(BOOL) SendPacketsToMstcp(HANDLE, const ETH_M_REQUEST* request) { pause(request); return send(to_mstcp, request); }

EXPORT(BOOL) SendPacketToMstcp(HANDLE, void* const* request)
{
    pause(request[1]);
    return TRUE;
}

EXPORT(BOOL) SendPacketsToAdaptersUnsorted(HANDLE, void** packets, DWORD number, DWORD* success)
{
    pause(packets[0]);
    *success = number;
    return send_result();
}

// Fails without touching the count, as ndisapi.dll before 3.8.2.
EXPORT(BOOL) SendPacketsToMstcpUnsorted(HANDLE, void**, DWORD, DWORD*)
{
    SetLastError(ERROR_GEN_FAILURE);
    return FALSE;
}

EXPORT(BOOL) InitializeFastIo(HANDLE, void* section, DWORD size) { return register_section(section, size); }

EXPORT(BOOL) AddSecondaryFastIo(HANDLE, void* section, DWORD size)
{
    pause();
    return register_section(section, size);
}

const char packet_event[] = "packet", wan_event[] = "WAN", adapter_list_event[] = "adapter list", hw_filter_event[] = "hardware filter";
EXPORT(BOOL) SetPacketEvent(HANDLE, HANDLE, HANDLE event) { return set_event(packet_event, event); }
EXPORT(BOOL) SetWANEvent(HANDLE, HANDLE event) { return set_event(wan_event, event); }
EXPORT(BOOL) SetAdapterListChangeEvent(HANDLE, HANDLE event) { return set_event(adapter_list_event, event); }
EXPORT(BOOL) SetHwPacketFilterEvent(HANDLE, HANDLE, HANDLE event) { return set_event(hw_filter_event, event); }

// ndisapi.dll returns names in the ANSI code page, which differs between systems.
EXPORT(BOOL) ConvertWindows2000AdapterName(const char*, char* name, DWORD size)
{
    if (size < sizeof(ansi_name))
        return FALSE;
    std::memcpy(name, ansi_name, sizeof(ansi_name));
    return TRUE;
}

EXPORT(void) TestFriendlyName(wchar_t* name, int length) { MultiByteToWideChar(CP_ACP, 0, ansi_name, -1, name, length); }
