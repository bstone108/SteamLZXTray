/* Release-feed logic of the native installer: version parsing, the GitHub /releases JSON, SHA256SUMS lookup, flavor
 * stamps, and the ordered list of candidates to try. Plain C with no Windows calls, so installer/tests can run it on
 * any OS (CI runs it before building the installer). */
#pragma once
#include <stddef.h>
#include "../src/asset-names.h"

#define INSTALLER    SLZX_InstallerExe
#define WITH_EXE     SLZX_WithFrameworkExe
#define NO_EXE       SLZX_FrameworkExe
#define SUMS_NAME    SLZX_SumsName

/* Exit code for "nothing to install": no release has a usable build for this copy and no newer installer exists, or
 * every candidate is permanently broken (missing asset, bad hash). The app remembers it and waits for a newer release.
 * Must match UpdateHandoff.NothingToInstallExitCode in the app. */
#define EXIT_NOTHING_TO_INSTALL 3

/* Only the asset names above are kept from a release (any number of other assets is ignored). */
#define MAX_KNOWN_ASSETS 8

typedef struct { int n[4]; int ok; } ver_t;
typedef struct { char name[128]; char url[1024]; } asset_t;
typedef struct {
    char tag[64];
    ver_t ver;
    int draft, pre;
    asset_t assets[MAX_KNOWN_ASSETS];
    int nassets;
} release_t;

enum { FLAVOR_UNKNOWN = -1, FLAVOR_FULL = 0, FLAVOR_LITE = 1 };

typedef struct {
    const release_t *rel;
    const char *exe;   /* asset name to download */
    int installer;     /* 1: a newer installer to hand off to; 0: an app build of the wanted flavor */
} candidate_t;

int  ci_equal(const char *a, const char *b);
ver_t parse_ver(const char *s);
int  cmp_ver(const ver_t *a, const ver_t *b);
void format_ver(const ver_t *v, char *out, size_t cap);
int  hex_eq(const char *a, const char *b);
int  hash_of_sums(const char *sums, const char *fileName, char out[65]);
int  next_page_url_utf8(const char *link, char *out, size_t cap);
int  is_known_asset(const char *name);
int  parse_page(const char *json, release_t **list, int *count, int *cap);
int  asset_url(const release_t *r, const char *name, char *url, size_t cap);
/* FLAVOR_LITE / FLAVOR_FULL from an exe Comments stamp such as "flavor=noframework", else FLAVOR_UNKNOWN. */
int  flavor_from_stamp(const char *comments);
/* Ordered candidates, best first: this installer's own release (when newer than the installed copy), then every other
 * release newer than the installed copy that has the wanted flavor, newest first, then installers newer than this one
 * and the installed copy, newest first. Each needs SHA256SUMS.txt. Drafts, prereleases and unparsable tags are skipped.
 * installed may be NULL (fresh install). Returns the count (at most cap). */
int  build_candidates(const release_t *list, int n, const ver_t *self, const ver_t *installed, int lite,
                      candidate_t *out, int cap);
