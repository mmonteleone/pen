// pen-mount: mounts the git filter's FUSE connection over a directory in another process's mount namespace.
//
//   pen-mount TARGET FD MOUNT
//
//   TARGET  a PID in this PID namespace, the init of the container whose mount namespace gets the mount (the
//           agent's, or dind's)
//   FD      a descriptor open on /dev/fuse, which pen-proxy serves once start.sh has dropped every privilege
//   MOUNT   an absolute path in TARGET's mount namespace: the export's root, reached there with no symlink on the way
//
// start.sh runs it as root with the capabilities the mount takes (SYS_ADMIN, and SYS_CHROOT for setns) before it
// drops them. The kernel refuses setns into a mount namespace from a multithreaded process, so this step can't be
// pen-proxy's. It's static and single-threaded, and it runs no other program: after setns every path is the
// target's, which the agent may control.
//
// In order, it:
//   1. checks FD is /dev/fuse;
//   2. opens TARGET's mount namespace as TARGET's user (its file system IDs), which needs no CAP_SYS_PTRACE: the
//      kernel lets a process open another's namespaces when their user and group IDs match, the other is dumpable,
//      and its capabilities are no more than the opener's;
//   3. enters it;
//   4. opens MOUNT without following any symlink (openat2 with RESOLVE_NO_SYMLINKS), so the agent can't send the
//      mount elsewhere; as TARGET's user if root can't: without CAP_DAC_READ_SEARCH, root can't search a directory
//      on the way that only its owner can (a project of mode 0700, say), and TARGET can reach every one of them;
//   5. checks MOUNT is a mount's root, and that what's mounted there is the fail-closed mount (read-only) with at
//      most filter mounts over it: the agent can't mount, but it can rename a directory above MOUNT and make a
//      plain one in its place, which this refuses rather than mount the filter where the agent chose;
//   6. clears the dead filter mounts a previous run left on top of MOUNT, each checked dead first (a filter mount
//      whose server is gone answers ENOTCONN), never the fail-closed mount below them: a filter mount that still
//      answers has a pen-proxy serving it, so it refuses rather than mount a second;
//   7. mounts the filter there, nosuid and nodev, through the descriptor from step 4, and checks it's the top mount.
//
// A dead filter mount is replaced in place where the kernel can (MOVE_MOUNT_BENEATH, Linux 6.5): the new mount goes
// in under the dead one, which is then detached, so the agent sees ENOTCONN and then the filter, never what's below.
// Elsewhere the dead mount is detached and the new one mounted right after: for that moment the agent sees the
// fail-closed mount below, an empty read-only directory, which Git takes for no repository.
//
// Exits 0 once mounted, and otherwise 1 with "pen-mount: <why>" on stderr. A filter mount whose server is alive but
// doesn't answer is given STATFS_PATIENCE seconds, after which SIGALRM ends pen-mount (its default action, the only
// one that cuts a FUSE request's wait short).

#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <sched.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/fsuid.h>
#include <sys/mount.h>
#include <sys/stat.h>
#include <sys/statfs.h>
#include <sys/syscall.h>
#include <sys/sysmacros.h>
#include <unistd.h>

// Linux's own, the same on every architecture; musl's headers may not name them.
#ifndef SYS_openat2
#define SYS_openat2 437
#endif
#ifndef SYS_move_mount
#define SYS_move_mount 429
#endif
#ifndef SYS_fsopen
#define SYS_fsopen 430
#endif
#ifndef SYS_fsconfig
#define SYS_fsconfig 431
#endif
#ifndef SYS_fsmount
#define SYS_fsmount 432
#endif

#define PEN_RESOLVE_NO_MAGICLINKS 0x02
#define PEN_RESOLVE_NO_SYMLINKS 0x04

#define PEN_FSOPEN_CLOEXEC 0x01
#define PEN_FSMOUNT_CLOEXEC 0x01
#define PEN_FSCONFIG_SET_FLAG 0
#define PEN_FSCONFIG_SET_STRING 1
#define PEN_FSCONFIG_CMD_CREATE 6
#define PEN_MOUNT_ATTR_NOSUID 0x02
#define PEN_MOUNT_ATTR_NODEV 0x04
#define PEN_MOVE_MOUNT_F_EMPTY_PATH 0x04
#define PEN_MOVE_MOUNT_T_EMPTY_PATH 0x40
#define PEN_MOVE_MOUNT_BENEATH 0x200

// statx's attribute for a mount's root (Linux 5.8); the kernel says in stx_attributes_mask whether it reports it.
#define PEN_STATX_ATTR_MOUNT_ROOT 0x2000

// /dev/fuse's device number.
#define FUSE_MAJOR 10
#define FUSE_MINOR 229

// The filter's mounts: their source, and their type as the mount table shows it.
#define FILTER_SOURCE "pen-git-filter"
#define FILTER_SUBTYPE "pen-git-filter"
#define FILTER_TYPE "fuse." FILTER_SUBTYPE

// More dead mounts than this on one directory means something keeps mounting there.
#define MAX_DEAD_MOUNTS 16

// How long a filter mount on top has to answer statfs, in seconds.
#define STATFS_PATIENCE 10

struct open_how {
  uint64_t flags;
  uint64_t mode;
  uint64_t resolve;
};

// What the mount table says of one mount.
struct mount_entry {
  int parent;
  int is_filter;
  int read_only;
  char point[PATH_MAX * 4 + 1];  // as escaped in the table
};

static const char *mount_path;

// The target's user and group, which the target's paths are resolved as.
static unsigned target_uid, target_gid;

static void die(const char *format, ...) __attribute__((noreturn, format(printf, 1, 2)));

static void die(const char *format, ...) {
  va_list args;
  va_start(args, format);
  fputs("pen-mount: ", stderr);
  vfprintf(stderr, format, args);
  fputc('\n', stderr);
  va_end(args);
  exit(1);
}

// A decimal number from 0 to max, with no sign, spaces or leading zero; or -1.
static long parse_number(const char *text, long max) {
  if (text[0] == '\0' || (text[0] == '0' && text[1] != '\0'))
    return -1;
  long value = 0;
  for (const char *c = text; *c != '\0'; c++) {
    if (*c < '0' || *c > '9')
      return -1;
    value = value * 10 + (*c - '0');
    if (value > max)
      return -1;
  }
  return value;
}

static void check_fuse_device(int fd) {
  struct stat st;
  if (fstat(fd, &st) != 0)
    die("descriptor %d isn't open: %s", fd, strerror(errno));
  if (!S_ISCHR(st.st_mode) || major(st.st_rdev) != FUSE_MAJOR || minor(st.st_rdev) != FUSE_MINOR)
    die("descriptor %d isn't /dev/fuse", fd);
  int flags = fcntl(fd, F_GETFL);
  if (flags < 0 || (flags & O_ACCMODE) != O_RDWR)
    die("descriptor %d isn't open on /dev/fuse to read and write", fd);
}

// Reads one of the Uid: or Gid: lines of /proc/<pid>/status, which must name one ID for real, effective, saved and
// file system access alike.
static unsigned read_id(const char *pid, const char *key) {
  char path[64];
  snprintf(path, sizeof path, "/proc/%s/status", pid);
  FILE *status = fopen(path, "re");
  if (status == NULL)
    die("can't read %s: %s", path, strerror(errno));
  char line[512];
  size_t length = strlen(key);
  while (fgets(line, sizeof line, status) != NULL) {
    if (strncmp(line, key, length) != 0)
      continue;
    unsigned ids[4];
    if (sscanf(line + length, "%u %u %u %u", &ids[0], &ids[1], &ids[2], &ids[3]) != 4)
      break;
    fclose(status);
    if (ids[1] != ids[0] || ids[2] != ids[0] || ids[3] != ids[0])
      die("process %s runs with more than one %s ID; it can't be the target", pid, key[0] == 'U' ? "user" : "group");
    return ids[0];
  }
  fclose(status);
  die("can't read the %s line of %s", key, path);
}

// Takes the target's user and group for file system access, as what's opened next is the target's.
static void become_target(void) {
  setfsgid(target_gid);
  setfsuid(target_uid);
  // Each returns the ID in force; -1, never valid, changes nothing.
  if ((unsigned)setfsuid((uid_t)-1) != target_uid || (unsigned)setfsgid((gid_t)-1) != target_gid)
    die("can't take the target's user %u and group %u", target_uid, target_gid);
}

// Turns back to root for file system access.
static void become_root(void) {
  setfsuid(0);
  setfsgid(0);
  if ((unsigned)setfsuid((uid_t)-1) != 0 || (unsigned)setfsgid((gid_t)-1) != 0)
    die("can't turn back to root after acting as the target's user");
}

// Opens the target's mount namespace as the target's user, then turns back to root.
static int open_target_namespace(const char *pid) {
  target_uid = read_id(pid, "Uid:");
  target_gid = read_id(pid, "Gid:");
  char path[64];
  snprintf(path, sizeof path, "/proc/%s/ns/mnt", pid);

  become_target();
  int ns = open(path, O_RDONLY | O_CLOEXEC);
  int error = errno;
  become_root();
  if (ns < 0)
    die("can't open %s as user %u and group %u: %s", path, target_uid, target_gid, strerror(error));

  // A target that shares this container's mount namespace isn't another container's.
  struct stat target, own;
  if (fstat(ns, &target) != 0 || stat("/proc/self/ns/mnt", &own) != 0)
    die("can't stat the mount namespaces: %s", strerror(errno));
  if (target.st_dev == own.st_dev && target.st_ino == own.st_ino)
    die("process %s shares this container's mount namespace", pid);
  return ns;
}

// Opens the mount point as a path only, without following a symlink anywhere on the way: as root, or where root may
// not search a directory on the way, as the target's user. Root goes first: on OrbStack's file sharing, a walk as the
// target's user was seen to leave the target's read-only mount over a file the host had just replaced detached.
static int open_mount_point(void) {
  struct open_how how = {
      .flags = O_PATH | O_DIRECTORY | O_CLOEXEC,
      .resolve = PEN_RESOLVE_NO_SYMLINKS | PEN_RESOLVE_NO_MAGICLINKS,
  };
  int fd = (int)syscall(SYS_openat2, AT_FDCWD, mount_path, &how, sizeof how);
  if (fd < 0 && errno == EACCES) {
    become_target();
    fd = (int)syscall(SYS_openat2, AT_FDCWD, mount_path, &how, sizeof how);
    int error = errno;
    become_root();
    errno = error;
  }
  if (fd >= 0)
    return fd;
  switch (errno) {
    case ELOOP:
      die("%s has a symlink on its way in the target; refusing to mount there", mount_path);
    case ENOENT:
      die("%s isn't there in the target", mount_path);
    case ENOTDIR:
      die("%s isn't a directory in the target", mount_path);
    case ENOSYS:
      die("this kernel has no openat2 (Linux 5.6 or later), which the mount needs");
    default:
      die("can't open %s in the target: %s", mount_path, strerror(errno));
  }
}

static void descriptor_path(char *path, size_t size, int fd) { snprintf(path, size, "/proc/self/fd/%d", fd); }

// The ID of the mount an open path is on.
static int mount_id_of(int fd) {
  char path[64];
  snprintf(path, sizeof path, "/proc/self/fdinfo/%d", fd);
  FILE *info = fopen(path, "re");
  if (info == NULL)
    die("can't read %s: %s", path, strerror(errno));
  char line[256];
  int id = -1;
  while (fgets(line, sizeof line, info) != NULL) {
    if (sscanf(line, "mnt_id: %d", &id) == 1)
      break;
  }
  fclose(info);
  if (id < 0)
    die("can't find the mount of %s in %s", mount_path, path);
  return id;
}

// Finds mount id in the target's mount table. Each line is: id, parent's id, device, root, mount point, options,
// optional fields ended by "-", then the type, source and super block options.
static int find_mount(int id, struct mount_entry *entry) {
  FILE *table = fopen("/proc/self/mountinfo", "re");
  if (table == NULL)
    die("can't read the target's mount table: %s", strerror(errno));
  char *line = NULL;
  size_t capacity = 0;
  int found = 0;
  while (!found && getline(&line, &capacity, table) >= 0) {
    int line_id, parent, offset;
    if (sscanf(line, "%d %d %*s %*s %n", &line_id, &parent, &offset) != 2 || line_id != id)
      continue;
    char *point = line + offset;
    char *end = strchr(point, ' ');
    char *separator = strstr(point, " - ");
    if (end == NULL || separator == NULL || (size_t)(end - point) >= sizeof entry->point)
      die("can't read mount %d in the target's mount table", id);
    memcpy(entry->point, point, (size_t)(end - point));
    entry->point[end - point] = '\0';
    // The mount's own options, which start with "ro" or "rw".
    const char *options = end + 1;
    char *type = separator + 3;
    size_t type_length = strcspn(type, " ");
    entry->parent = parent;
    entry->read_only = strncmp(options, "ro", 2) == 0 && (options[2] == ',' || options[2] == ' ');
    entry->is_filter = type_length == strlen(FILTER_TYPE) && strncmp(type, FILTER_TYPE, type_length) == 0;
    found = 1;
  }
  free(line);
  fclose(table);
  return found;
}

// Tells whether a mount point as the mount table shows it (space, tab, newline and backslash escaped as \ooo) is
// path.
static int point_is(const char *escaped, const char *path) {
  while (*escaped != '\0') {
    char c = *escaped++;
    if (c == '\\' && escaped[0] >= '0' && escaped[0] <= '3' && escaped[1] >= '0' && escaped[1] <= '7' &&
        escaped[2] >= '0' && escaped[2] <= '7') {
      c = (char)(((escaped[0] - '0') << 6) | ((escaped[1] - '0') << 3) | (escaped[2] - '0'));
      escaped += 3;
    }
    if (*path++ != c)
      return 0;
  }
  return *path == '\0';
}

// Refuses an open mount point that isn't a mount's root: a plain directory at MOUNT is one the agent made, after
// moving away the one the fail-closed mount was on.
static void check_mount_root(int point, const struct mount_entry *top) {
  struct statx found;
  if (statx(point, "", AT_EMPTY_PATH, 0, &found) != 0)
    die("can't stat %s in the target: %s", mount_path, strerror(errno));
  int is_root = (found.stx_attributes_mask & PEN_STATX_ATTR_MOUNT_ROOT) != 0
                    ? (found.stx_attributes & PEN_STATX_ATTR_MOUNT_ROOT) != 0
                    // A kernel that doesn't say (before 5.8): the top mount there must be mounted at MOUNT itself.
                    : point_is(top->point, mount_path);
  if (!is_root)
    die("%s isn't where a file system is mounted in the target (a directory above it was moved?); refusing to "
        "mount there",
        mount_path);
}

// Finds the top mount at the open mount point, and checks the filter belongs there: MOUNT is a mount's root, and the
// mounts there are the filter's, if any, over a read-only one, the fail-closed mount.
static void read_target(int point, struct mount_entry *top) {
  if (!find_mount(mount_id_of(point), top))
    die("can't find the mount at %s in the target's mount table", mount_path);
  check_mount_root(point, top);
  static struct mount_entry entry, below;
  entry = *top;
  for (int depth = 0; entry.is_filter; depth++) {
    if (depth > MAX_DEAD_MOUNTS)
      die("more than %d git filter mounts at %s", MAX_DEAD_MOUNTS, mount_path);
    if (!find_mount(entry.parent, &below) || strcmp(below.point, entry.point) != 0)
      die("the git filter mounted at %s isn't over the fail-closed mount there; refusing to mount", mount_path);
    entry = below;
  }
  if (!entry.read_only)
    die("what's mounted at %s in the target isn't read-only, so it isn't the fail-closed mount the git filter goes "
        "over; refusing to mount there",
        mount_path);
}

// Refuses a filter mount on top that its server still answers for: only a dead one may be cleared.
static void check_dead(int point) {
  struct statfs found;
  alarm(STATFS_PATIENCE);
  int result = fstatfs(point, &found);
  int error = errno;
  alarm(0);
  if (result == 0)
    die("a git filter that still answers is mounted at %s: another pen-proxy serves it; refusing to mount a second",
        mount_path);
  if (error != ENOTCONN)
    die("can't tell whether the git filter mounted at %s is dead: %s", mount_path, strerror(error));
}

// Makes the filter's mount, not yet attached anywhere, with the new mount API. Returns -1 where the kernel or a
// seccomp profile doesn't offer that API, before anything has used the descriptor; once the file system is created
// from it, a failure is the caller's end, as the descriptor's connection can't be mounted again.
static int create_detached_mount(int fuse_fd) {
  int fs = (int)syscall(SYS_fsopen, "fuse", PEN_FSOPEN_CLOEXEC);
  if (fs < 0)
    return -1;
  char fd_text[16];
  snprintf(fd_text, sizeof fd_text, "%d", fuse_fd);
  int configured = syscall(SYS_fsconfig, fs, PEN_FSCONFIG_SET_STRING, "source", FILTER_SOURCE, 0) == 0 &&
                   syscall(SYS_fsconfig, fs, PEN_FSCONFIG_SET_STRING, "subtype", FILTER_SUBTYPE, 0) == 0 &&
                   syscall(SYS_fsconfig, fs, PEN_FSCONFIG_SET_STRING, "fd", fd_text, 0) == 0 &&
                   syscall(SYS_fsconfig, fs, PEN_FSCONFIG_SET_STRING, "rootmode", "40000", 0) == 0 &&
                   syscall(SYS_fsconfig, fs, PEN_FSCONFIG_SET_STRING, "user_id", "0", 0) == 0 &&
                   syscall(SYS_fsconfig, fs, PEN_FSCONFIG_SET_STRING, "group_id", "0", 0) == 0 &&
                   syscall(SYS_fsconfig, fs, PEN_FSCONFIG_SET_FLAG, "allow_other", NULL, 0) == 0;
  if (!configured) {
    close(fs);
    return -1;
  }
  if (syscall(SYS_fsconfig, fs, PEN_FSCONFIG_CMD_CREATE, NULL, NULL, 0) != 0)
    die("can't create the git filter's file system: %s", strerror(errno));
  int mount_fd = (int)syscall(SYS_fsmount, fs, PEN_FSMOUNT_CLOEXEC, PEN_MOUNT_ATTR_NOSUID | PEN_MOUNT_ATTR_NODEV);
  if (mount_fd < 0)
    die("can't make the git filter's mount: %s", strerror(errno));
  close(fs);
  return mount_fd;
}

// Attaches a mount made by create_detached_mount on the open mount point, beneath what's mounted there if beneath.
static int attach(int mount_fd, int point, int beneath) {
  unsigned flags = PEN_MOVE_MOUNT_F_EMPTY_PATH | PEN_MOVE_MOUNT_T_EMPTY_PATH;
  if (beneath)
    flags |= PEN_MOVE_MOUNT_BENEATH;
  return (int)syscall(SYS_move_mount, mount_fd, "", point, "", flags);
}

// Mounts the filter on the open mount point with the classic mount call.
static void mount_on(int point, int fuse_fd) {
  char target[64], options[128];
  descriptor_path(target, sizeof target, point);
  snprintf(options, sizeof options, "fd=%d,rootmode=40000,user_id=0,group_id=0,allow_other", fuse_fd);
  if (mount(FILTER_SOURCE, target, FILTER_TYPE, MS_NOSUID | MS_NODEV, options) != 0)
    die("can't mount the git filter at %s: %s", mount_path, strerror(errno));
}

static void detach(int point) {
  char target[64];
  descriptor_path(target, sizeof target, point);
  if (umount2(target, MNT_DETACH) != 0)
    die("can't detach the dead git filter mount at %s: %s", mount_path, strerror(errno));
}

int main(int argc, char **argv) {
  if (argc != 4)
    die("usage: pen-mount TARGET FD MOUNT");
  const char *target = argv[1];
  long fuse_fd = parse_number(argv[2], INT_MAX);
  mount_path = argv[3];
  if (parse_number(target, INT_MAX) <= 0)
    die("TARGET must be a PID");
  if (fuse_fd < 3)
    die("FD must be a descriptor above 2");
  if (mount_path[0] != '/' || strlen(mount_path) >= PATH_MAX)
    die("MOUNT must be an absolute path");

  check_fuse_device((int)fuse_fd);
  int ns = open_target_namespace(target);
  if (setns(ns, CLONE_NEWNS) != 0)
    die("can't enter process %s's mount namespace: %s", target, strerror(errno));
  close(ns);

  // Every path from here on is the target's.
  static struct mount_entry top, below;
  int point = open_mount_point();
  read_target(point, &top);
  for (int dead = 1; top.is_filter; dead++) {
    if (dead > MAX_DEAD_MOUNTS)
      die("more than %d dead git filter mounts at %s", MAX_DEAD_MOUNTS, mount_path);
    check_dead(point);
    if (find_mount(top.parent, &below) && below.is_filter && strcmp(below.point, top.point) == 0) {
      // Another dead one below: this one just goes.
      detach(point);
      close(point);
      point = open_mount_point();
      read_target(point, &top);
      continue;
    }

    // The last dead one: the new mount takes its place, beneath it where the kernel can.
    int replacement = create_detached_mount((int)fuse_fd);
    if (replacement >= 0 && attach(replacement, point, 1) == 0) {
      detach(point);
      fprintf(stderr, "pen-mount: replaced the dead git filter mount at %s in place\n", mount_path);
    } else {
      detach(point);
      close(point);
      // Checked again only for what read_target checks, to keep the moment the agent sees what's below short.
      point = open_mount_point();
      read_target(point, &top);
      if (top.is_filter)
        die("another git filter mount showed at %s while the dead one was cleared", mount_path);
      if (replacement < 0)
        mount_on(point, (int)fuse_fd);
      else if (attach(replacement, point, 0) != 0)
        die("can't attach the git filter at %s: %s", mount_path, strerror(errno));
      fprintf(stderr, "pen-mount: detached the dead git filter mount at %s and mounted again\n", mount_path);
    }
    if (replacement >= 0)
      close(replacement);
    close(point);
    goto mounted;
  }
  mount_on(point, (int)fuse_fd);
  close(point);

mounted:
  point = open_mount_point();
  if (!find_mount(mount_id_of(point), &top) || !top.is_filter)
    die("the git filter isn't the top mount at %s after mounting", mount_path);
  close(point);
  return 0;
}
