// pen-mount: mounts the git filter's FUSE connection over a directory in another process's mount namespace, or binds
// a path the session protects over itself there.
//
//   pen-mount [--read-only] [--pinned] [--namespace-of INIT] TARGET FD MOUNT
//   pen-mount --protect self-bind|read-only TARGET PATH
//
//   --read-only     mount the filter read-only, so the kernel refuses every change there (EROFS) before the filter
//                   sees it: a linked worktree's common dir outside the project, served in dind
//   --pinned        MOUNT is a nested clone's .git: mount only over the fail-closed mount the session started with
//   --namespace-of  TARGET must be in the mount namespace of INIT, this PID namespace's init (dind's, whose every
//                   capability keeps it from being the target itself): checked once TARGET's namespace is entered,
//                   so a TARGET that died, and a process of another container that took its PID, is refused
//   TARGET          a PID in this PID namespace whose mount namespace gets the mount: the init of the agent's
//                   container, or a process with no capabilities in dind's (an anchor)
//   FD        a descriptor open on /dev/fuse, which pen-proxy serves once start.sh has dropped every privilege
//   MOUNT     an absolute path in TARGET's mount namespace: the export's root, reached there with no symlink on the way
//
// start.sh runs it as root with the capabilities the mount takes (SYS_ADMIN, and SYS_CHROOT for setns) before it
// drops them. The kernel refuses setns into a mount namespace from a multithreaded process, so this step can't be
// pen-proxy's. It's static and single-threaded, and it runs no other program: after setns every path is the
// target's, which the agent may control.
//
// In order, it:
//   1. checks FD is /dev/fuse (and with --namespace-of, reads INIT's root mount from its mount table here);
//   2. opens MOUNT in this container, where pen-proxy serves it, without following any symlink, and exits 3, mounting
//      nothing, where no directory is there that way (the host removed it, or put something else there): pen-proxy
//      leaves that export to the watcher, like the rest of the tree, until a directory is there again;
//   3. opens TARGET's mount namespace as TARGET's user (its file system IDs), which needs no CAP_SYS_PTRACE: the
//      kernel lets a process open another's namespaces when their user and group IDs match, the other is dumpable,
//      and its capabilities are no more than the opener's;
//   4. enters it, and with --namespace-of checks its root is INIT's root mount (mount IDs are never shared between
//      namespaces, so only INIT's own namespace has that mount);
//   5. opens MOUNT without following any symlink (openat2 with RESOLVE_NO_SYMLINKS), so the agent can't send the
//      mount elsewhere; as TARGET's user if root can't: without CAP_DAC_READ_SEARCH, root can't search a directory
//      on the way that only its owner can (a project of mode 0700, say), and TARGET can reach every one of them;
//   6. checks the nearest directory above MOUNT that's a mount's root (the project's) is the one pen-proxy reaches at
//      that path in this container, and makes each directory between it and MOUNT a mount's root by binding it over
//      itself, so the agent can't rename it (EBUSY) and send MOUNT's path elsewhere; or, where no directory above
//      MOUNT is a mount's root but "/" (a linked worktree's common dir outside the project, whose fail-closed mount
//      Docker made on the target's root file system), checks "/" and each directory on the way are root's with no
//      group or other write, on a read-only root file system where the target is root (the root-fs rule below);
//   7. where MOUNT isn't a mount's root, mounts a fresh empty read-only tmpfs there, the fail-closed mount;
//   8. checks MOUNT is a mount's root, and that what's mounted there is the fail-closed mount (read-only) with at
//      most filter mounts over it;
//   9. clears the dead filter mounts a previous run left on top of MOUNT, each checked dead first (a filter mount
//      whose server is gone answers ENOTCONN, or ECONNREFUSED if it never got as far as serving), never the
//      fail-closed mount below them: a filter mount that still answers has a pen-proxy serving it, so it refuses
//      rather than mount a second;
//  10. mounts the filter there, nosuid and nodev (and with --read-only, read-only), through the descriptor from step 5,
//      and checks it's the top mount
//      and that each directory from step 6 is still a mount's root, the same one.
//
// Session start makes the fail-closed mount, so step 7 finds nothing to do on the first run; step 6 binds the
// directories between the project and a submodule's checkout then, which no Docker bind does, since Docker would
// follow a symlink at one on the host. Otherwise steps 6 and 7 are for a session whose host removed or recreated
// MOUNT or a directory above it: the kernel detaches the target's mounts over a directory that's gone, the
// fail-closed one and the filter included, and the agent finds whatever is now at the path; the filter's connection
// ends, and pen-proxy fails so start.sh runs this again, once nothing in the target still holds the old directory.
// (A rename on the host detaches nothing: it carries the target's mounts along to the new path.) The fresh
// fail-closed mount keeps fail-closed's promise for what's there: before it the agent already reached that directory
// directly, and with it the agent reaches only the empty mount, and the filter on top, which serves that same
// directory with its rules. Every directory steps 6 and 7 mount over must be the one pen-proxy reaches at the same
// path in this container (the same device and inode), so the filter serves exactly what it covers and a mount never
// lands outside the tree. What the agent put in that directory while nothing covered it is the watcher's to move
// aside, as anywhere in the tree.
//
// A dead filter mount is replaced in place where the kernel can (MOVE_MOUNT_BENEATH, Linux 6.5): the new mount goes
// in under the dead one, which is then detached, so the agent sees ENOTCONN and then the filter, never what's below.
// Elsewhere the dead mount is detached and the new one mounted right after: for that moment the agent sees the
// fail-closed mount below, an empty read-only tmpfs, which Git takes for no repository.
//
// The root-fs rule. A linked worktree's common dir outside the project is served at its own path, where Docker made
// the target's fail-closed mount and, on the target's root file system, the directories on the way to it. Those
// directories hold nothing of the host's and aren't the ones pen-proxy reaches at their paths (its own root file
// system's), so they can't be checked as served or bound over themselves; nothing the agent does to them changes a
// host file or what pen-proxy serves, since the common dir is reachable in the target only through the mounts at
// MOUNT. They must still keep MOUNT's path where the agent's Git looks: the agent, which runs with no capabilities,
// can't rename or replace a directory owned by root with no group or other write, unless it's root itself (under
// rootless Docker), when the root file system must be read-only. Anything else there refuses the mount.
//
// With --pinned (a nested clone's .git), MOUNT must be the directory the session started with, never another the host
// put at its path. Where MOUNT isn't a mount's root in the target, or isn't there, the kernel took the fail-closed
// mount there away with the directory it was on, so right after step 4 it exits 3, as step 2 does, mounting and
// binding nothing, and never makes the fresh fail-closed mount of step 7: a directory the host removed, replaced or
// moved (or one above it) is never mounted over again, pen-proxy doesn't serve it, and the watcher moves it aside.
// Docker's own fail-closed mount there at session start, and the parents' binds that carry it along, are what tie
// MOUNT to the directory the session started with; once mounted, MOUNT must still be the directory pen-proxy reached
// at that path in step 2, by device, inode and birth time.
//
// With --protect, it binds PATH, a file or directory in the project, over itself in TARGET's mount namespace, before
// start.sh mounts the git filter: "self-bind" a directory, read-write, so the agent can't rename it away and put
// something else at a protected path below it (EBUSY), and "read-only" a protected file or directory, whose new mount
// is then made read-only (EROFS). The bind is recursive, so the mounts Docker made inside a directory (a hidden file's,
// the fail-closed mount of a git dir the filter serves) stay where they are, carried along. In order, it:
//   1. opens PATH in this container without following any symlink, and exits 3, binding nothing, where nothing is
//      there that way (the host removed it: pen-proxy fails, so start.sh runs this again, once something is there);
//      refuses a symlink there or on the way, and anything but a directory for "self-bind" or a regular file or
//      directory for "read-only";
//   2. enters TARGET's mount namespace, as for the filter;
//   3. checks the directory holding PATH is a mount's root there (the project, or a directory bound over itself just
//      before, as start.sh goes parents first), so the agent can't rename it, and the one pen-proxy reaches at that
//      path here;
//   4. opens PATH there without following any symlink, and checks it's what step 1 found (device, inode and type);
//   5. leaves PATH alone where it's a mount's root already, from an earlier run (start.sh runs again whenever pen-proxy
//      restarts), never stacking a mount or undoing one; but for "read-only", where that top mount is writable, makes
//      it read-only as step 6 does. Nothing but pen-mount mounts there: Docker's mounts in the project (a hidden
//      file's, a replaced one's, the fail-closed mount of a git dir the filter serves) are at paths pen protects none
//      of, nor any above a path the filter serves, and the agent can't mount. So a writable mount whose root is what
//      step 1 found, at a path made read-only, is pen-mount's own bind from step 6, left before it was made read-only
//      (pen-mount was stopped in between), and finishing it is what that run would have done;
//   6. binds PATH over itself through the descriptor from step 4, so its path isn't looked up again, and for
//      "read-only" makes the new mount read-only, keeping its nosuid, nodev and noexec, which the kernel may lock;
//   7. checks PATH is now a mount's root, still what step 1 found, read-only for "read-only", and the directory holding
//      it is still the mount's root it was.
// Docker would resolve a bind's source on the host following a symlink there, which another session's agent in a
// project holding this one could swap in after pen's last look; pen-mount never follows one, and binds only what
// pen-proxy reaches at the same path. It exits 0 once PATH is protected, saying what it did with "pen-mount: <what>"
// on stdout, so a refusal on stderr isn't lost among them; 3 as above; 4 when it refuses (what's at PATH or the
// directory holding it isn't what it must be); and otherwise 1, each with "pen-mount: <why>" on stderr. pen-proxy
// doesn't take its word for which paths it bound anew: it tells the mounts apart itself.
//
// On success it prints the device, inode and birth time of the directory pen-proxy reached at MOUNT in this container
// in step 2, read together there, as "<st_dev>:<st_ino>:<seconds>.<nanoseconds>" (decimal), or with "-" for the birth
// time where the file system records none, and a newline, for pen-proxy to serve and keep only that directory there.
// The birth time tells the directory from one made in its place once it's removed, which ext4 gives the same inode.
//
// Exits 0 once mounted, 3 when step 2 finds no directory (or --pinned finds MOUNT isn't the session's), and otherwise
// 1 with "pen-mount: <why>" on stderr. A filter mount whose server is alive but doesn't answer is given
// STATFS_PATIENCE seconds, after which SIGALRM ends pen-mount (its default action, the only one that cuts a FUSE
// request's wait short).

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
#define PEN_RESOLVE_IN_ROOT 0x10

#define PEN_FSOPEN_CLOEXEC 0x01
#define PEN_FSMOUNT_CLOEXEC 0x01
#define PEN_FSCONFIG_SET_FLAG 0
#define PEN_FSCONFIG_SET_STRING 1
#define PEN_FSCONFIG_CMD_CREATE 6
#define PEN_MOUNT_ATTR_RDONLY 0x01
#define PEN_MOUNT_ATTR_NOSUID 0x02
#define PEN_MOUNT_ATTR_NODEV 0x04
#define PEN_MOVE_MOUNT_F_EMPTY_PATH 0x04
#define PEN_MOVE_MOUNT_T_EMPTY_PATH 0x40
#define PEN_MOVE_MOUNT_BENEATH 0x200

// statx's attribute for a mount's root (Linux 5.8); the kernel says in stx_attributes_mask whether it reports it.
#define PEN_STATX_ATTR_MOUNT_ROOT 0x2000

// statx's flag to answer from what the kernel holds, never asking the file system (AT_STATX_DONT_SYNC).
#define PEN_AT_STATX_DONT_SYNC 0x4000

// /dev/fuse's device number.
#define FUSE_MAJOR 10
#define FUSE_MINOR 229

// The filter's mounts: their source, and their type as the mount table shows it.
#define FILTER_SOURCE "pen-git-filter"
#define FILTER_SUBTYPE "pen-git-filter"
#define FILTER_TYPE "fuse." FILTER_SUBTYPE

// More dead mounts than this on one directory means something keeps mounting there.
#define MAX_DEAD_MOUNTS 16

// The most directories above MOUNT it binds over themselves.
#define MAX_PARENTS 64

// The source the fresh fail-closed mount shows in the mount table.
#define CLOSED_SOURCE "pen-git-closed"

// The exit status for an export with no directory to mount over, or a protected path that isn't there.
#define EXIT_NO_DIRECTORY 3

// The exit status for a protected path pen-mount refuses to bind (--protect).
#define EXIT_REFUSED 4

// statfs's f_flags for the per-mount flags a read-only remount keeps (ST_NOSUID, ST_NODEV and ST_NOEXEC).
#define PEN_ST_NOSUID 0x02
#define PEN_ST_NODEV 0x04
#define PEN_ST_NOEXEC 0x08

// How long a filter mount on top has to answer statfs, in seconds.
#define STATFS_PATIENCE 10

struct pen_open_how {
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

// Whether MOUNT is pinned (--pinned): mounted only over the fail-closed mount the session started with.
static int pinned;

// Whether the filter is mounted read-only (--read-only).
static int filter_read_only;

// With --namespace-of, the ID of INIT's root mount, read from its mount table before setns; otherwise -1.
static long init_root_mount = -1;

// This container's root, held across setns: the paths pen-proxy serves are resolved from it.
static int proxy_root = -1;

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

static void refuse(const char *format, ...) __attribute__((noreturn, format(printf, 1, 2)));

// Like die, but exits EXIT_REFUSED: what's at a protected path isn't what it must be.
static void refuse(const char *format, ...) {
  va_list args;
  va_start(args, format);
  fputs("pen-mount: ", stderr);
  vfprintf(stderr, format, args);
  fputc('\n', stderr);
  va_end(args);
  exit(EXIT_REFUSED);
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

// Opens a path as a path only (a directory only where directory is set), without following a symlink anywhere on the
// way or at its end: from dirfd, AT_FDCWD for the target's paths or proxy_root with PEN_RESOLVE_IN_ROOT for this
// container's; as root, or where root may not search a directory on the way, as the target's user. Root goes first: on
// OrbStack's file sharing, a walk as the target's user was seen to leave the target's read-only mount over a file the
// host had just replaced detached. Returns -1 with errno set when it can't.
static int open_path(int dirfd, const char *path, uint64_t resolve, int directory) {
  struct pen_open_how how = {
      .flags = O_PATH | O_CLOEXEC | (directory ? O_DIRECTORY : 0),
      .resolve = PEN_RESOLVE_NO_SYMLINKS | PEN_RESOLVE_NO_MAGICLINKS | resolve,
  };
  int fd = (int)syscall(SYS_openat2, dirfd, path, &how, sizeof how);
  if (fd < 0 && errno == EACCES) {
    become_target();
    fd = (int)syscall(SYS_openat2, dirfd, path, &how, sizeof how);
    int error = errno;
    become_root();
    errno = error;
  }
  return fd;
}

// Opens a directory as a path only, as open_path does.
static int open_directory(int dirfd, const char *path, uint64_t resolve) { return open_path(dirfd, path, resolve, 1); }

// Opens a directory in the target, dying where it can't.
static int open_in_target(const char *path) {
  int fd = open_directory(AT_FDCWD, path, 0);
  if (fd >= 0)
    return fd;
  switch (errno) {
    case ELOOP:
      die("%s has a symlink on its way in the target; refusing to mount there", path);
    case ENOENT:
      die("%s isn't there in the target", path);
    case ENOTDIR:
      die("%s isn't a directory in the target", path);
    case ENOSYS:
      die("this kernel has no openat2 (Linux 5.6 or later), which the mount needs");
    default:
      die("can't open %s in the target: %s", path, strerror(errno));
  }
}

// Opens the mount point in the target.
static int open_mount_point(void) { return open_in_target(mount_path); }

// Stats the directory pen-proxy reaches at path in this container, without following a symlink: 0, or -1 with errno.
static int stat_served(const char *path, struct stat *st) {
  int fd = open_directory(proxy_root, path, PEN_RESOLVE_IN_ROOT);
  if (fd < 0)
    return -1;
  int result = fstat(fd, st);
  int error = errno;
  close(fd);
  errno = error;
  return result;
}

// The kernel's struct statx, the same on every architecture (linux/stat.h): only the birth time is read.
struct birth_statx {
  uint32_t mask;
  uint32_t blksize;
  uint64_t attributes;
  uint32_t nlink, uid, gid;
  uint16_t mode, spare0;
  uint64_t ino, size, blocks, attributes_mask;
  struct {
    int64_t sec;
    uint32_t nsec;
    int32_t reserved;
  } atime, btime, ctime, mtime;
  uint32_t rdev_major, rdev_minor, dev_major, dev_minor;
  uint64_t spare[14];
};

#define BIRTH_MASK 0x800  // STATX_BTIME

// The directory pen-proxy reaches at a path in this container, as identify_served read it.
struct served_dir {
  dev_t dev;
  ino_t ino;
  // "<seconds>.<nanoseconds>", or "-" where its file system records none.
  char birth[48];
};

// Reads the device, inode and birth time of the directory pen-proxy reaches at path in this container, all three
// through one descriptor, so they're one directory's: 0, or -1 with errno.
static int identify_served(const char *path, struct served_dir *dir) {
  int fd = open_directory(proxy_root, path, PEN_RESOLVE_IN_ROOT);
  if (fd < 0)
    return -1;
  struct stat st;
  struct birth_statx stx;
  memset(&stx, 0, sizeof stx);
  long result = fstat(fd, &st);
  if (result == 0)
    result = syscall(SYS_statx, fd, "", AT_EMPTY_PATH, BIRTH_MASK, &stx);
  int error = errno;
  close(fd);
  errno = error;
  if (result != 0)
    return -1;
  dir->dev = st.st_dev;
  dir->ino = st.st_ino;
  if (stx.mask & BIRTH_MASK)
    snprintf(dir->birth, sizeof dir->birth, "%lld.%09u", (long long)stx.btime.sec, (unsigned)stx.btime.nsec);
  else
    snprintf(dir->birth, sizeof dir->birth, "-");
  return 0;
}

// Refuses a directory open in the target that isn't the one pen-proxy reaches at path in this container.
static void check_served(int fd, const char *path) {
  struct stat found, served;
  if (fstat(fd, &found) != 0)
    die("can't stat %s in the target: %s", path, strerror(errno));
  if (stat_served(path, &served) != 0)
    die("can't open %s in pen-proxy's container: %s", path, strerror(errno));
  if (found.st_dev != served.st_dev || found.st_ino != served.st_ino)
    die("%s in the target isn't the directory pen-proxy serves at that path (device and inode %u:%u %llu, not "
        "%u:%u %llu); refusing to mount there",
        path, major(found.st_dev), minor(found.st_dev), (unsigned long long)found.st_ino, major(served.st_dev),
        minor(served.st_dev), (unsigned long long)served.st_ino);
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

// Reads the ID of the root mount of process pid's mount namespace from its mount table here, before setns: the one
// mount there at "/". Anyone may read a process's mount table; one that shows no mount at "/", or more than one, isn't
// a namespace this can vouch for.
static long read_root_mount(const char *pid) {
  char path[64];
  snprintf(path, sizeof path, "/proc/%s/mountinfo", pid);
  FILE *table = fopen(path, "re");
  if (table == NULL)
    die("can't read %s: %s", path, strerror(errno));
  char *line = NULL;
  size_t capacity = 0;
  long root = -1;
  int found = 0;
  while (getline(&line, &capacity, table) >= 0) {
    int id, offset;
    if (sscanf(line, "%d %*d %*s %*s %n", &id, &offset) != 1)
      continue;
    if (strncmp(line + offset, "/ ", 2) != 0)
      continue;
    root = id;
    found++;
  }
  free(line);
  fclose(table);
  if (found != 1)
    die("process %s's mount table shows %d mounts at /, not one; refusing to mount", pid, found);
  return root;
}

#define MNT_ID_MASK 0x1000  // STATX_MNT_ID (Linux 5.8)

// Checks, once in the target's mount namespace, that its root is INIT's root mount (--namespace-of): the target is
// in INIT's namespace, not another container's.
static void check_namespace(const char *target) {
  int root = open_in_target("/");
  struct birth_statx stx;
  memset(&stx, 0, sizeof stx);
  if (syscall(SYS_statx, root, "", AT_EMPTY_PATH, MNT_ID_MASK, &stx) != 0)
    die("can't stat the target's root: %s", strerror(errno));
  // The kernel's stx_mnt_id is the first word after stx_dev_minor.
  long id = (stx.mask & MNT_ID_MASK) ? (long)stx.spare[0] : mount_id_of(root);
  close(root);
  if (id != init_root_mount)
    die("process %s isn't in the mount namespace of this PID namespace's init (its root is mount %ld, not %ld); "
        "refusing to mount there",
        target, id, init_root_mount);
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

// Tells whether an open directory in the target is a mount's root.
static int is_mount_root(int fd, const char *path) {
  struct statx found;
  // Whether it's a mount's root comes from the mount, not the file system. Older kernels' FUSE (5.15's among them)
  // asks its server for attributes gone stale even when none are asked for, so a dead filter mount at path, which a
  // remount replaces, would answer ENOTCONN.
  if (statx(fd, "", AT_EMPTY_PATH | PEN_AT_STATX_DONT_SYNC, 0, &found) != 0)
    die("can't stat %s in the target: %s", path, strerror(errno));
  if ((found.stx_attributes_mask & PEN_STATX_ATTR_MOUNT_ROOT) != 0)
    return (found.stx_attributes & PEN_STATX_ATTR_MOUNT_ROOT) != 0;
  // A kernel that doesn't say (before 5.8): the mount there must be mounted at path itself.
  static struct mount_entry entry;
  if (!find_mount(mount_id_of(fd), &entry))
    die("can't find the mount at %s in the target's mount table", path);
  return point_is(entry.point, path);
}

// Leaves a pinned MOUNT that isn't the directory the session started with, exiting EXIT_NO_DIRECTORY: one that isn't
// there in the target, or isn't a mount's root there, as the kernel took the fail-closed mount away with the
// directory it was on.
static void check_pinned(void) {
  int point = open_directory(AT_FDCWD, mount_path, 0);
  if (point < 0 && errno != ENOENT && errno != ENOTDIR && errno != ELOOP)
    close(open_mount_point());  // dies saying why
  if (point < 0 || !is_mount_root(point, mount_path)) {
    fprintf(stderr,
            "pen-mount: %s isn't the directory the session started with in the target (the host removed, replaced "
            "or moved it or a directory above it); not mounting the git filter there\n",
            mount_path);
    exit(EXIT_NO_DIRECTORY);
  }
  close(point);
}

// Refuses an open mount point that isn't a mount's root: the fail-closed mount was made there just before.
static void check_mount_root(int point) {
  if (!is_mount_root(point, mount_path))
    die("%s isn't where a file system is mounted in the target (a directory above it was moved?); refusing to "
        "mount there",
        mount_path);
}

// The directories above MOUNT bind_parents made or found mounts' roots, as lengths of MOUNT's prefixes, outermost
// first: check_parents checks them again once the filter is mounted.
static size_t parents[MAX_PARENTS];
static int parent_count;

// Copies the first length bytes of MOUNT, a directory above it, into path.
static void prefix_of(char *path, size_t length) {
  memcpy(path, mount_path, length);
  path[length] = '\0';
}

// Whether the directories above MOUNT are on the target's root file system, under the root-fs rule.
static int on_root_fs;

// Checks "/" and each directory above MOUNT, all on the target's root file system, under the root-fs rule: each is
// root's, with no group or other write, and where the target is root, the root file system is read-only.
static void check_root_fs(void) {
  static char path[PATH_MAX];
  static struct mount_entry root_mount;
  int root = open_in_target("/");
  int root_mount_id = mount_id_of(root);
  if (!find_mount(root_mount_id, &root_mount))
    die("can't find the target's root file system in its mount table");
  if (target_uid == 0 && !root_mount.read_only)
    die("the target runs as root on a writable root file system, where it could rename the directories above %s; "
        "refusing to mount there",
        mount_path);
  close(root);
  for (size_t length = 0;;) {
    if (length == 0) {
      snprintf(path, sizeof path, "/");
    } else {
      prefix_of(path, length);
    }
    int fd = open_in_target(path);
    struct stat st;
    if (fstat(fd, &st) != 0)
      die("can't stat %s in the target: %s", path, strerror(errno));
    if (mount_id_of(fd) != root_mount_id)
      die("%s, above %s, isn't on the target's root file system; refusing to mount there", path, mount_path);
    if (st.st_uid != 0 || (st.st_mode & (S_IWGRP | S_IWOTH)) != 0)
      die("%s, above %s on the target's root file system, isn't root's with no group or other write, so the agent "
          "could rename it; refusing to mount there",
          path, mount_path);
    close(fd);
    const char *next = strchr(mount_path + length + 1, '/');
    if (next == NULL)
      break;
    length = (size_t)(next - mount_path);
  }
}

// Binds each directory above MOUNT that isn't a mount's root, up to the nearest one that is, over itself (step 6),
// recursively, so whatever is mounted inside it stays where it is. Each, and that nearest mount's root but for "/",
// must be the directory pen-proxy reaches at that path in this container: a target with another directory mounted
// there isn't the one the filter serves. A directory that's a mount point can't be renamed by the agent (EBUSY).
// Where the nearest is "/", the directories above MOUNT are on the target's root file system, and go by the root-fs
// rule instead (check_root_fs), bound over nothing.
static void bind_parents(void) {
  static char path[PATH_MAX];
  size_t found[MAX_PARENTS];
  int count = 0;
  for (size_t length = strlen(mount_path);;) {
    while (length > 0 && mount_path[--length] != '/') {
    }
    // "/", the root of the target's mount namespace, is a mount's root.
    if (length == 0) {
      on_root_fs = 1;
      check_root_fs();
      return;
    }
    prefix_of(path, length);
    int fd = open_in_target(path);
    int is_root = is_mount_root(fd, path);
    if (is_root)
      check_served(fd, path);
    close(fd);
    if (is_root)
      break;
    if (count == MAX_PARENTS)
      die("more than %d directories above %s in the target aren't where a file system is mounted", MAX_PARENTS,
          mount_path);
    found[count++] = length;
  }

  // Outermost first, each opened again by path: a bind moves the paths below it onto the new mount.
  for (int i = count - 1; i >= 0; i--) {
    prefix_of(path, found[i]);
    int fd = open_in_target(path);
    if (!is_mount_root(fd, path)) {
      check_served(fd, path);
      char target[64];
      descriptor_path(target, sizeof target, fd);
      if (mount(target, target, NULL, MS_BIND | MS_REC, NULL) != 0)
        die("can't bind %s over itself in the target: %s", path, strerror(errno));
      fprintf(stderr, "pen-mount: bound %s over itself in the target\n", path);
    }
    close(fd);
    parents[parent_count++] = found[i];
  }
}

// Checks each directory bind_parents made or found a mount's root still is, and is still the one pen-proxy reaches
// at that path: the agent may have moved one before it was bound, or the host since.
static void check_parents(void) {
  static char path[PATH_MAX];
  if (on_root_fs)
    check_root_fs();
  for (int i = 0; i < parent_count; i++) {
    prefix_of(path, parents[i]);
    int fd = open_in_target(path);
    if (!is_mount_root(fd, path))
      die("%s, above %s, isn't where a file system is mounted in the target after mounting", path, mount_path);
    check_served(fd, path);
    close(fd);
  }
}

// Mounts a fresh fail-closed mount on the open directory (step 7): an empty read-only tmpfs, as session start's is.
static void mount_closed(int point) {
  char target[64];
  descriptor_path(target, sizeof target, point);
  if (mount(CLOSED_SOURCE, target, "tmpfs", MS_RDONLY | MS_NOSUID | MS_NODEV | MS_NOEXEC, "mode=0555") != 0)
    die("can't mount a fail-closed mount at %s in the target: %s", mount_path, strerror(errno));
}

// Finds the top mount at the open mount point, and checks the filter belongs there: MOUNT is a mount's root, and the
// mounts there are the filter's, if any, over a read-only one, the fail-closed mount.
static void read_target(int point, struct mount_entry *top) {
  if (!find_mount(mount_id_of(point), top))
    die("can't find the mount at %s in the target's mount table", mount_path);
  check_mount_root(point);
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
  // ECONNREFUSED: the connection failed before it was set up (its server never answered INIT), and never serves.
  if (error != ENOTCONN && error != ECONNREFUSED)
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
  unsigned attributes = PEN_MOUNT_ATTR_NOSUID | PEN_MOUNT_ATTR_NODEV | (filter_read_only ? PEN_MOUNT_ATTR_RDONLY : 0);
  int mount_fd = (int)syscall(SYS_fsmount, fs, PEN_FSMOUNT_CLOEXEC, attributes);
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
  unsigned long flags = MS_NOSUID | MS_NODEV | (filter_read_only ? MS_RDONLY : 0);
  if (mount(FILTER_SOURCE, target, FILTER_TYPE, flags, options) != 0)
    die("can't mount the git filter at %s: %s", mount_path, strerror(errno));
}

static void detach(int point) {
  char target[64];
  descriptor_path(target, sizeof target, point);
  if (umount2(target, MNT_DETACH) != 0)
    die("can't detach the dead git filter mount at %s: %s", mount_path, strerror(errno));
}

// Opens a protected path, or the directory holding one, in the target (--protect), refusing one that isn't there that
// way.
static int open_protected(const char *path, int directory) {
  int fd = open_path(AT_FDCWD, path, 0, directory);
  if (fd >= 0)
    return fd;
  switch (errno) {
    case ELOOP:
      refuse("%s has a symlink on its way, or is one, in the target; refusing to protect it", path);
    case ENOENT:
    case ENOTDIR:
      refuse("%s isn't there in the target, as pen-proxy's container has it; refusing to protect it", path);
    default:
      die("can't open %s in the target: %s", path, strerror(errno));
  }
}

// Refuses an open path in the target that isn't the file or directory pen-proxy reaches there (served): another
// device, inode or type.
static void check_protected(int fd, const char *path, const struct stat *served) {
  struct stat found;
  if (fstat(fd, &found) != 0)
    die("can't stat %s in the target: %s", path, strerror(errno));
  if (found.st_dev != served->st_dev || found.st_ino != served->st_ino ||
      (found.st_mode & S_IFMT) != (served->st_mode & S_IFMT))
    refuse("%s in the target isn't what pen-proxy's container has at that path (device and inode %u:%u %llu, not "
           "%u:%u %llu); refusing to protect it",
           path, major(found.st_dev), minor(found.st_dev), (unsigned long long)found.st_ino, major(served->st_dev),
           minor(served->st_dev), (unsigned long long)served->st_ino);
}

// Checks the directory holding the protected path (holder, a prefix of it) is a mount's root in the target, so the
// agent can't rename it, and the one pen-proxy reaches at that path here.
static void check_holder(const char *holder) {
  struct stat served;
  if (stat_served(holder, &served) != 0)
    refuse("can't open %s, which holds %s, in pen-proxy's container: %s; refusing to protect it", holder, mount_path,
           strerror(errno));
  int fd = open_protected(holder, 1);
  if (!is_mount_root(fd, holder))
    refuse("%s, which holds %s, isn't where a file system is mounted in the target, so it could be renamed; refusing "
           "to protect %s",
           holder, mount_path, mount_path);
  check_protected(fd, holder, &served);
  close(fd);
}

// Makes the mount on top at the open path, a mount's root, read-only, keeping the flags the kernel may lock on it.
static void make_read_only(int point) {
  struct statfs found;
  if (fstatfs(point, &found) != 0)
    die("can't read the mount flags at %s in the target: %s", mount_path, strerror(errno));
  unsigned long flags = MS_REMOUNT | MS_BIND | MS_RDONLY;
  if (found.f_flags & PEN_ST_NOSUID)
    flags |= MS_NOSUID;
  if (found.f_flags & PEN_ST_NODEV)
    flags |= MS_NODEV;
  if (found.f_flags & PEN_ST_NOEXEC)
    flags |= MS_NOEXEC;
  // Without an atime flag, a remount keeps the mount's own.
  char target[64];
  descriptor_path(target, sizeof target, point);
  if (mount(NULL, target, NULL, flags, NULL) != 0)
    die("can't make %s read-only in the target: %s", mount_path, strerror(errno));
}

// Tells whether the mount on top at the open path, a mount's root, is read-only.
static int is_read_only(int point) {
  static struct mount_entry top;
  if (!find_mount(mount_id_of(point), &top))
    die("can't find the mount at %s in the target's mount table", mount_path);
  return top.read_only;
}

// Binds a protected path over itself in the target's mount namespace (--protect): see the top of this file.
static void protect(const char *target, int read_only) {
  // Step 1: what pen-proxy reaches at PATH here.
  struct stat served;
  int fd = open_path(proxy_root, mount_path, PEN_RESOLVE_IN_ROOT, 0);
  if (fd < 0) {
    switch (errno) {
      case ENOENT:
      case ENOTDIR:
        fprintf(stderr, "pen-mount: %s isn't there in pen-proxy's container; not protecting it\n", mount_path);
        exit(EXIT_NO_DIRECTORY);
      case ELOOP:
        refuse("%s has a symlink on its way, or is one, in pen-proxy's container; refusing to protect it", mount_path);
      case ENOSYS:
        die("this kernel has no openat2 (Linux 5.6 or later), which the mount needs");
      default:
        die("can't open %s in pen-proxy's container: %s", mount_path, strerror(errno));
    }
  }
  if (fstat(fd, &served) != 0)
    die("can't stat %s in pen-proxy's container: %s", mount_path, strerror(errno));
  close(fd);
  if (!read_only && !S_ISDIR(served.st_mode))
    refuse("%s isn't a directory in pen-proxy's container; refusing to bind it over itself", mount_path);
  if (read_only && !S_ISDIR(served.st_mode) && !S_ISREG(served.st_mode))
    refuse("%s isn't a regular file or a directory in pen-proxy's container; refusing to protect it", mount_path);

  // Step 2.
  int ns = open_target_namespace(target);
  if (setns(ns, CLONE_NEWNS) != 0)
    die("can't enter process %s's mount namespace: %s", target, strerror(errno));
  close(ns);

  // Step 3.
  static char holder[PATH_MAX];
  size_t length = (size_t)(strrchr(mount_path, '/') - mount_path);
  if (length == 0)
    refuse("%s is in /, not in a project; refusing to protect it", mount_path);
  prefix_of(holder, length);
  check_holder(holder);

  // Steps 4 and 5.
  int point = open_protected(mount_path, 0);
  check_protected(point, mount_path, &served);
  // What it did, for its note: a verb, then what follows PATH.
  const char *verb = read_only ? "protected" : "bound";
  const char *rest = read_only ? "in the target" : "over itself in the target";
  if (is_mount_root(point, mount_path)) {
    if (!read_only || is_read_only(point)) {
      close(point);
      printf("pen-mount: %s is %s in the target already\n", mount_path, read_only ? "protected" : "bound over itself");
      return;
    }
    // Its own bind from a run stopped before step 6 made it read-only (see the top of this file).
    make_read_only(point);
    close(point);
    point = open_protected(mount_path, 0);
    rest = "in the target, finishing the bind an earlier run left writable";
  } else {
    // Step 6.
    char path[64];
    descriptor_path(path, sizeof path, point);
    if (mount(path, path, NULL, MS_BIND | MS_REC, NULL) != 0)
      die("can't bind %s over itself in the target: %s", mount_path, strerror(errno));
    close(point);
    point = open_protected(mount_path, 0);
    check_protected(point, mount_path, &served);
    if (!is_mount_root(point, mount_path))
      die("%s isn't where a file system is mounted in the target after binding it over itself", mount_path);
    if (read_only) {
      make_read_only(point);
      close(point);
      point = open_protected(mount_path, 0);
    }
  }

  // Step 7.
  check_protected(point, mount_path, &served);
  if (!is_mount_root(point, mount_path) || (read_only && !is_read_only(point)))
    die("%s isn't %s in the target after mounting", mount_path, read_only ? "read-only" : "bound over itself");
  close(point);
  check_holder(holder);
  printf("pen-mount: %s %s %s\n", verb, mount_path, rest);
}

// Takes the target's user and group, and holds this container's root and mount namespace, for the walks from
// proxy_root across setns.
static void open_proxy_root(const char *target) {
  target_uid = read_id(target, "Uid:");
  target_gid = read_id(target, "Gid:");
  proxy_root = open("/", O_PATH | O_DIRECTORY | O_CLOEXEC);
  if (proxy_root < 0)
    die("can't open this container's root: %s", strerror(errno));
  // Held open, never read: once pen-mount has left it, a mount namespace nothing else holds (a shell that ran
  // pen-mount by exec) is torn down, and the walks from proxy_root would no longer cross its mounts.
  if (open("/proc/self/ns/mnt", O_RDONLY | O_CLOEXEC) < 0)
    die("can't open this container's mount namespace: %s", strerror(errno));
}

// Runs pen-mount --protect KIND TARGET PATH.
static int run_protect(int argc, char **argv) {
  if (argc != 5 || (strcmp(argv[2], "self-bind") != 0 && strcmp(argv[2], "read-only") != 0))
    die("usage: pen-mount --protect self-bind|read-only TARGET PATH");
  const char *target = argv[3];
  mount_path = argv[4];
  if (parse_number(target, INT_MAX) <= 0)
    die("TARGET must be a PID");
  if (mount_path[0] != '/' || strlen(mount_path) >= PATH_MAX)
    die("PATH must be an absolute path");
  open_proxy_root(target);
  protect(target, strcmp(argv[2], "read-only") == 0);
  return 0;
}

int main(int argc, char **argv) {
  if (argc > 1 && strcmp(argv[1], "--protect") == 0)
    return run_protect(argc, argv);
  const char *init = NULL;
  for (;;) {
    if (argc > 1 && strcmp(argv[1], "--read-only") == 0 && !filter_read_only) {
      filter_read_only = 1;
      argv++;
      argc--;
    } else if (argc > 1 && strcmp(argv[1], "--pinned") == 0 && !pinned) {
      pinned = 1;
      argv++;
      argc--;
    } else if (argc > 2 && strcmp(argv[1], "--namespace-of") == 0 && init == NULL) {
      init = argv[2];
      argv += 2;
      argc -= 2;
    } else {
      break;
    }
  }
  if (argc != 4)
    die("usage: pen-mount [--read-only] [--pinned] [--namespace-of INIT] TARGET FD MOUNT, or pen-mount --protect "
        "self-bind|read-only TARGET PATH");
  const char *target = argv[1];
  long fuse_fd = parse_number(argv[2], INT_MAX);
  mount_path = argv[3];
  if (parse_number(target, INT_MAX) <= 0)
    die("TARGET must be a PID");
  if (fuse_fd < 3)
    die("FD must be a descriptor above 2");
  if (mount_path[0] != '/' || strlen(mount_path) >= PATH_MAX)
    die("MOUNT must be an absolute path");

  if (init != NULL && parse_number(init, INT_MAX) <= 0)
    die("INIT must be a PID");

  check_fuse_device((int)fuse_fd);
  if (init != NULL)
    init_root_mount = read_root_mount(init);
  open_proxy_root(target);
  static struct served_dir served;
  if (identify_served(mount_path, &served) != 0) {
    switch (errno) {
      case ENOENT:
      case ENOTDIR:
      case ELOOP:
        fprintf(stderr,
                "pen-mount: %s isn't a directory reached without a symlink in pen-proxy's container; not mounting "
                "the git filter there\n",
                mount_path);
        return EXIT_NO_DIRECTORY;
      case ENOSYS:
        die("this kernel has no openat2 (Linux 5.6 or later), which the mount needs");
      default:
        die("can't open %s in pen-proxy's container: %s", mount_path, strerror(errno));
    }
  }

  int ns = open_target_namespace(target);
  if (setns(ns, CLONE_NEWNS) != 0)
    die("can't enter process %s's mount namespace: %s", target, strerror(errno));
  close(ns);
  if (init != NULL)
    check_namespace(target);

  // Every path from here on is the target's, but for those opened from proxy_root.
  static struct mount_entry top, below;
  if (pinned)
    check_pinned();
  int point = open_mount_point();
  close(point);
  bind_parents();
  point = open_mount_point();
  if (!is_mount_root(point, mount_path)) {
    // A pinned MOUNT was the session's a moment ago: the host has just taken it.
    if (pinned)
      check_pinned();
    // The host took the fail-closed mount away (step 7).
    check_served(point, mount_path);
    mount_closed(point);
    close(point);
    fprintf(stderr, "pen-mount: mounted a fresh fail-closed mount at %s in the target\n", mount_path);
    point = open_mount_point();
  }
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
  check_parents();
  static struct served_dir now;
  if (pinned && (identify_served(mount_path, &now) != 0 || now.dev != served.dev || now.ino != served.ino
                 || strcmp(now.birth, served.birth) != 0))
    die("%s in pen-proxy's container changed while the git filter was mounted over it", mount_path);
  printf("%llu:%llu:%s\n", (unsigned long long)served.dev, (unsigned long long)served.ino, served.birth);
  return 0;
}
