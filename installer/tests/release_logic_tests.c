/* Tests for installer/release_logic.c (plain C; CI runs them before building the installer).
 * Build: cc tests/release_logic_tests.c release_logic.c   or   cl tests\release_logic_tests.c release_logic.c */
#define _CRT_SECURE_NO_WARNINGS
#include "../release_logic.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static int g_failed, g_checks;
#define CHECK(cond, msg) do { g_checks++; if (!(cond)) { g_failed++; printf("FAIL  %s (line %d)\n", msg, __LINE__); } } while (0)

/* ---- a tiny GitHub-shaped feed builder ---- */
static char g_json[1 << 18];
static void feed_begin(void) { strcpy(g_json, "["); }
static void feed_release(const char *tag, int draft, int pre, const char *assetsCsv)
{
    char *p = g_json + strlen(g_json);
    if (p[-1] == '}') *p++ = ',';
    p += sprintf(p, "{\"url\":\"u\",\"author\":{\"login\":\"x\",\"name\":\"nested-not-a-release\",\"id\":1},"
                    "\"tag_name\":\"%s\",\"name\":\"Steam LZX Tray {x} [y]\",\"draft\":%s,\"prerelease\":%s,"
                    "\"body\":\"notes with \\\"quotes\\\", {braces} and [brackets]\\n\\u2713\",\"assets\":[",
        tag, draft ? "true" : "false", pre ? "true" : "false");
    char csv[2048];
    strcpy(csv, assetsCsv);
    int first = 1;
    for (char *a = strtok(csv, ","); a; a = strtok(NULL, ","))
    {
        p += sprintf(p, "%s{\"id\":7,\"name\":\"%s\",\"label\":\"\",\"uploader\":{\"login\":\"b\",\"name\":null},"
                        "\"browser_download_url\":\"https://example.invalid/%s/%s\",\"size\":1}", first ? "" : ",", a, tag, a);
        first = 0;
    }
    strcpy(p, "]}");
}
static void feed_end(void) { strcat(g_json, "]"); }

static release_t *g_list;
static int g_n, g_cap;
static void parse_feed(void)
{
    free(g_list);
    g_list = NULL;
    g_n = g_cap = 0;
    CHECK(parse_page(g_json, &g_list, &g_n, &g_cap), "feed parses");
}

#define ALL   SUMS_NAME "," INSTALLER "," WITH_EXE "," NO_EXE ",a.zip,b.zip"
#define INST_ONLY SUMS_NAME "," INSTALLER

static ver_t V(const char *s) { return parse_ver(s); }

static void test_versions(void)
{
    ver_t a = V("v2026.12.04.05"), b = V("2026.12.4.5"), c = V("V2026.12.04.10");
    CHECK(a.ok && b.ok && cmp_ver(&a, &b) == 0, "padded and unpadded versions compare equal");
    CHECK(cmp_ver(&c, &a) > 0, "build 10 is newer than build 05 (numeric, not text)");
    CHECK(!V("v2026.12.04.05-beta").ok && !V("2026.12.04").ok && !V("2026.12.04.05.1").ok && !V("nightly").ok && !V("v2026.12.04.70000").ok,
        "prerelease marks, wrong part counts, names and out-of-range parts are not versions");
    char out[32];
    format_ver(&b, out, sizeof(out));
    CHECK(strcmp(out, "2026.12.04.05") == 0, "versions format zero-padded");
}

static void test_sums(void)
{
    const char *sums =
        "# comment\r\n"
        "0990eed535755a2d39ffc04d778ab344a47d790acaf05deaeb55259aa2592d2d  SteamLZXTray-withframework.exe\r\n"
        "456B164D100DE40E06328765E1F91700796212B32438D411AEB0A471040CC961 *dist/SteamLZXTray.exe\n"
        "tooshort  SteamLZXTray-noframework.exe\n";
    char h[65];
    CHECK(hash_of_sums(sums, "SteamLZXTray-withframework.exe", h) && hex_eq(h, "0990eed535755a2d39ffc04d778ab344a47d790acaf05deaeb55259aa2592d2d"),
        "sums: plain line found");
    CHECK(hash_of_sums(sums, "steamlzxtray.exe", h) && hex_eq(h, "456b164d100de40e06328765e1f91700796212b32438d411aeb0a471040cc961"),
        "sums: binary marker, path prefix, upper-case hash and case-insensitive name");
    CHECK(!hash_of_sums(sums, "SteamLZXTray-noframework.exe", h), "sums: a malformed hash is not a match");
    CHECK(!hash_of_sums(sums, "SteamLZXTray-full.exe", h), "sums: an unlisted file is not a match");
}

static void test_link(void)
{
    char out[256];
    CHECK(next_page_url_utf8("<https://api.github.com/x?page=2>; rel=\"next\", <https://api.github.com/x?page=5>; rel=\"last\"", out, sizeof(out))
        && strcmp(out, "https://api.github.com/x?page=2") == 0, "Link: rel=next is followed");
    CHECK(!next_page_url_utf8("<https://api.github.com/x?page=1>; rel=\"prev\"", out, sizeof(out)), "Link: no next on the last page");
    CHECK(!next_page_url_utf8("", out, sizeof(out)), "Link: empty header");
}

static void test_stamps(void)
{
    CHECK(flavor_from_stamp("flavor=noframework") == FLAVOR_LITE && flavor_from_stamp("flavor=framework") == FLAVOR_LITE
        && flavor_from_stamp("framework-dependent") == FLAVOR_LITE, "noframework stamps (and old aliases) are lite");
    CHECK(flavor_from_stamp("flavor=withframework") == FLAVOR_FULL && flavor_from_stamp("selfcontained") == FLAVOR_FULL,
        "withframework stamps (and the old alias) are full");
    CHECK(flavor_from_stamp("") == FLAVOR_UNKNOWN && flavor_from_stamp("Steam LZX Tray installer") == FLAVOR_UNKNOWN && flavor_from_stamp(NULL) == FLAVOR_UNKNOWN,
        "no stamp is unknown, so runtime detection decides");
}

static void test_parse(void)
{
    feed_begin();
    /* 20 unrelated assets before the known ones: the old 16-asset array would have dropped them. */
    char many[2048] = "";
    for (int i = 0; i < 20; i++) { char a[32]; sprintf(a, "extra%02d.pdb,", i); strcat(many, a); }
    strcat(many, ALL);
    feed_release("v2026.12.04.06", 0, 0, many);
    feed_release("v2026.12.04.05", 1, 0, ALL);
    feed_release("v2026.12.04.04", 0, 1, ALL);
    feed_end();
    parse_feed();
    CHECK(g_n == 3, "every release object is read");
    CHECK(strcmp(g_list[0].tag, "v2026.12.04.06") == 0 && g_list[0].ver.ok, "tag_name is the top-level key, not a nested name");
    CHECK(g_list[0].nassets == 4 && asset_url(&g_list[0], INSTALLER, NULL, 0) && asset_url(&g_list[0], SUMS_NAME, NULL, 0)
        && asset_url(&g_list[0], WITH_EXE, NULL, 0) && asset_url(&g_list[0], NO_EXE, NULL, 0),
        "known assets after 20 unrelated ones are kept; unrelated ones are ignored");
    char url[256];
    CHECK(asset_url(&g_list[0], NO_EXE, url, sizeof(url)) && strstr(url, "/v2026.12.04.06/" NO_EXE), "download URL is read");
    CHECK(g_list[1].draft && !g_list[1].pre && g_list[2].pre && !g_list[2].draft, "draft and prerelease flags");
}

static int count_cands(const char *self, const char *installed, int lite, candidate_t *c)
{
    ver_t s = V(self), i = V(installed ? installed : "x");
    return build_candidates(g_list, g_n, &s, installed ? &i : NULL, lite, c, 64);
}

static void test_candidates(void)
{
    candidate_t c[64];
    int n;
    feed_begin();
    feed_release("v2026.12.04.04", 0, 0, ALL);
    feed_release("v2026.12.04.03", 0, 0, ALL);
    feed_release("v2026.12.04.01", 0, 0, ALL);
    feed_release("v2026.12.04.02", 0, 0, ALL); /* out of order on purpose */
    feed_end();
    parse_feed();

    n = count_cands("2026.12.04.03", NULL, 1, c);
    CHECK(n == 5 && strcmp(c[0].rel->tag, "v2026.12.04.03") == 0 && !c[0].installer && strcmp(c[0].exe, NO_EXE) == 0,
        "fresh install: this installer's own release first");
    CHECK(c[4].installer && strcmp(c[4].rel->tag, "v2026.12.04.04") == 0, "a newer installer comes after every app build");
    CHECK(strcmp(c[1].rel->tag, "v2026.12.04.04") == 0 && strcmp(c[2].rel->tag, "v2026.12.04.02") == 0 && strcmp(c[3].rel->tag, "v2026.12.04.01") == 0,
        "then the other releases with the flavor, newest first (the fallbacks if the first is broken)");

    n = count_cands("2026.12.04.04", "2026.12.04.02", 0, c);
    CHECK(n == 2 && strcmp(c[0].rel->tag, "v2026.12.04.04") == 0 && strcmp(c[0].exe, WITH_EXE) == 0 && strcmp(c[1].rel->tag, "v2026.12.04.03") == 0,
        "--update: only releases newer than the installed copy; never a downgrade or reinstall");

    n = count_cands("2026.12.04.04", "2026.12.04.04", 1, c);
    CHECK(n == 0, "already newest and installed: nothing to install (exit code tells the app to wait)");

    /* Newest release broken for one flavor, installers newer than this one available. */
    feed_begin();
    feed_release("v2026.12.04.07", 0, 0, INST_ONLY);
    feed_release("v2026.12.04.06", 0, 0, SUMS_NAME "," INSTALLER "," WITH_EXE);
    feed_release("v2026.12.04.05", 0, 0, ALL);
    feed_release("v2026.12.04.04", 0, 0, ALL);
    feed_release("v2026.12.04.08", 0, 0, INSTALLER "," NO_EXE);      /* no sums: never used */
    feed_release("v2026.12.04.09", 1, 0, ALL);                       /* draft */
    feed_release("v2026.12.04.10", 0, 1, ALL);                       /* prerelease */
    feed_end();
    parse_feed();
    n = count_cands("2026.12.04.05", "2026.12.04.04", 1, c);
    CHECK(n == 3 && !c[0].installer && strcmp(c[0].rel->tag, "v2026.12.04.05") == 0
        && c[1].installer && strcmp(c[1].rel->tag, "v2026.12.04.07") == 0 && c[2].installer && strcmp(c[2].rel->tag, "v2026.12.04.06") == 0,
        "lite: own release, then newer installers newest first; drafts, prereleases and releases without sums never");
    n = count_cands("2026.12.04.05", "2026.12.04.04", 0, c);
    CHECK(n == 4 && strcmp(c[0].rel->tag, "v2026.12.04.05") == 0 && strcmp(c[1].rel->tag, "v2026.12.04.06") == 0 && !c[1].installer
        && c[2].installer && c[3].installer, "full: own release, newer full release, then newer installers");
    n = count_cands("2026.12.04.07", "2026.12.04.05", 1, c);
    CHECK(n == 0, "the newest installer with no lite build anywhere newer: nothing to install");
}

/* Brute force: random feeds and broken assets. Walk the installer chain the way bootstrap.c does: try candidates in
 * order, skip broken ones, hand off to a newer installer, stop at an install or at "nothing to install". Every chain
 * must end, every handoff must go to a strictly newer installer, nothing at or below the installed copy is installed,
 * and if any usable newer build of the flavor exists, the chain installs one. */
static unsigned g_seed = 12345;
static unsigned rnd(void) { g_seed = g_seed * 1103515245u + 12345u; return (g_seed >> 16) & 0x7fff; }

static void test_bruteforce(void)
{
    static const char *names[4] = { SUMS_NAME, INSTALLER, WITH_EXE, NO_EXE };
    int chains = 0, installs = 0, nothing = 0;
    for (int iter = 0; iter < 20000; iter++)
    {
        int nrel = 1 + (int)(rnd() % 7);
        int broken[8][4];
        feed_begin();
        for (int r = 0; r < nrel; r++)
        {
            char tag[32], csv[256] = "";
            sprintf(tag, "v2026.12.04.%02d", r + 1);
            for (int a = 0; a < 4; a++)
            {
                broken[r][a] = (rnd() % 6) == 0;     /* listed but 404 / bad hash */
                if (rnd() % 5 == 0) continue;        /* not listed */
                if (csv[0]) strcat(csv, ",");
                strcat(csv, names[a]);
            }
            feed_release(tag, rnd() % 12 == 0, rnd() % 12 == 0, csv[0] ? csv : "x.zip");
        }
        feed_end();
        parse_feed();
        int lite = (int)(rnd() % 2);
        int instN = (int)(rnd() % (nrel + 1));    /* 0 = fresh */
        int selfN = 1 + (int)(rnd() % nrel);
        char s[32], i[32];
        sprintf(s, "2026.12.04.%02d", selfN);
        sprintf(i, "2026.12.04.%02d", instN);
        ver_t installed = V(i);
        chains++;
        int hops = 0, done = 0, installedOne = 0;
        while (!done)
        {
            candidate_t c[64];
            ver_t self = V(s);
            int n = build_candidates(g_list, g_n, &self, instN ? &installed : NULL, lite, c, 64);
            int picked = -1;
            for (int k = 0; k < n && picked < 0; k++)
            {
                int r = c[k].rel->ver.n[3] - 1;
                int a = c[k].installer ? 1 : (lite ? 3 : 2);
                if (broken[r][a] || broken[r][0]) continue;   /* the asset or its sums is broken: next candidate */
                picked = k;
            }
            if (picked < 0) { nothing++; done = 1; break; }
            const candidate_t *p = &c[picked];
            if (instN) CHECK(cmp_ver(&p->rel->ver, &installed) > 0, "never installs or hands off at/below the installed copy");
            if (!p->installer) { installs++; installedOne = 1; done = 1; break; }
            CHECK(cmp_ver(&p->rel->ver, &self) > 0, "a handoff always goes to a strictly newer installer");
            format_ver(&p->rel->ver, s, sizeof(s));
            if (++hops > 16) { CHECK(0, "installer chain did not end"); break; }
        }
        /* If a usable build of this flavor newer than the installed copy exists, the chain must not end empty. */
        int usableExists = 0;
        for (int r = 0; r < g_n; r++)
        {
            const release_t *x = &g_list[r];
            int rr = x->ver.n[3] - 1;
            if (x->draft || x->pre || !asset_url(x, SUMS_NAME, NULL, 0) || broken[rr][0]) continue;
            if (!asset_url(x, lite ? NO_EXE : WITH_EXE, NULL, 0) || broken[rr][lite ? 3 : 2]) continue;
            if (instN && cmp_ver(&x->ver, &installed) <= 0) continue;
            usableExists = 1;
        }
        if (usableExists && !installedOne) CHECK(0, "a usable newer build of the flavor exists, but the chain ended with nothing");
    }
    CHECK(chains == 20000 && installs + nothing == chains, "brute force walked every chain to an end");
    printf("      brute force: %d chains, %d installed, %d nothing-to-install\n", chains, installs, nothing);
}

int main(void)
{
    test_versions();
    test_sums();
    test_link();
    test_stamps();
    test_parse();
    test_candidates();
    test_bruteforce();
    free(g_list);
    if (g_failed) printf("%d of %d checks failed.\n", g_failed, g_checks);
    else printf("All %d release-logic checks passed.\n", g_checks);
    return g_failed ? 1 : 0;
}
