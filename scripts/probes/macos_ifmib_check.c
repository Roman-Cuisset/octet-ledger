/*
 * ABI verification probe for macOS (Intel x86_64 and Apple Silicon arm64).
 * Compile and run during Mission 2 native macOS qualification:
 *   clang -Wall -Wextra scripts/probes/macos_ifmib_check.c -o /tmp/macos_ifmib_check && /tmp/macos_ifmib_check
 */
#include <stdio.h>
#include <stddef.h>
#include <sys/types.h>
#include <sys/socket.h>
#include <sys/sysctl.h>
#include <net/if.h>
#include <net/if_mib.h>
#include <ifaddrs.h>

int main(void) {
    printf("CTL_NET=%d PF_LINK=%d NETLINK_GENERIC=%d IFMIB_IFDATA=%d IFDATA_GENERAL=%d\n",
           CTL_NET, PF_LINK, NETLINK_GENERIC, IFMIB_IFDATA, IFDATA_GENERAL);
    printf("AF_LINK=%d\n", AF_LINK);
    printf("sizeof(ifmibdata)=%zu\n", sizeof(struct ifmibdata));
    printf("offsetof(ifmibdata, ifmd_flags)=%zu\n", offsetof(struct ifmibdata, ifmd_flags));
    printf("offsetof(ifmibdata, ifmd_data)=%zu\n", offsetof(struct ifmibdata, ifmd_data));
    printf("sizeof(ifmd_data)=%zu\n", sizeof(((struct ifmibdata *)0)->ifmd_data));
    printf("sizeof(if_data)=%zu\n", sizeof(struct if_data));
    printf("sizeof(if_data64)=%zu\n", sizeof(struct if_data64));
    printf("offsetof(if_data, ifi_ibytes)=%zu obytes=%zu baudrate=%zu\n",
           offsetof(struct if_data, ifi_ibytes),
           offsetof(struct if_data, ifi_obytes),
           offsetof(struct if_data, ifi_baudrate));
    printf("offsetof(if_data64, ifi_ibytes)=%zu obytes=%zu baudrate=%zu\n",
           offsetof(struct if_data64, ifi_ibytes),
           offsetof(struct if_data64, ifi_obytes),
           offsetof(struct if_data64, ifi_baudrate));
    printf("sizeof(ifaddrs)=%zu next=%zu name=%zu flags=%zu addr=%zu data=%zu\n",
           sizeof(struct ifaddrs),
           offsetof(struct ifaddrs, ifa_next),
           offsetof(struct ifaddrs, ifa_name),
           offsetof(struct ifaddrs, ifa_flags),
           offsetof(struct ifaddrs, ifa_addr),
           offsetof(struct ifaddrs, ifa_data));
    if (sizeof(struct ifmibdata) != 180 ||
        offsetof(struct ifmibdata, ifmd_flags) != 20 ||
        offsetof(struct ifmibdata, ifmd_data) != 52 ||
        sizeof(struct if_data64) != 128 ||
        offsetof(struct if_data64, ifi_ibytes) != 64 ||
        offsetof(struct if_data64, ifi_obytes) != 72 ||
        offsetof(struct if_data64, ifi_baudrate) != 16) {
        fprintf(stderr, "ABI mismatch detected against MacOsMibParser expectations!\n");
        return 1;
    }
    printf("MACOS_ABI_OK=1\n");
    return 0;
}
