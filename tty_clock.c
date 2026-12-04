#define _POSIX_C_SOURCE 200809L

#include <curses.h>
#include <errno.h>
#include <signal.h>
#include <stdbool.h>
#include <stdio.h>
#include <string.h>
#include <sys/select.h>
#include <time.h>
#include <unistd.h>

// cc tty_clock.c -o tty_clock -O2 -s -mtune=native -lncurses -lrt && ./tty_clock

#define CHAR_W 8   // 1文字の幅
#define CHAR_H 8   // 1文字の高さ
#define SPACE_X 1  // 横方向の文字間隔
#define SPACE_Y 1  // 縦方向の行間隔
#define CELL_W (CHAR_W + SPACE_X)
#define CELL_H (CHAR_H + SPACE_Y)

enum {
    PAIR_DIGIT = 1,
    PAIR_BG    = 2,
};

static volatile sig_atomic_t g_quit    = 0;
static volatile sig_atomic_t g_refresh = 0;

static const char *const *get_glyph(char ch)
{
    static const char *const digits[10][CHAR_H] = {
        { // 0
            " ****** ",
            "*     **",
            "*    * *",
            "*   *  *",
            "*  *   *",
            "* *    *",
            "**     *",
            " ****** ",
        },
        { // 1
            "   **   ",
            "  ***   ",
            "   **   ",
            "   **   ",
            "   **   ",
            "   **   ",
            "   **   ",
            " ****** ",
        },
        { // 2
            " ****** ",
            "*      *",
            "       *",
            "  ***** ",
            " *      ",
            "*       ",
            "*       ",
            "********",
        },
        { // 3
            " ****** ",
            "*      *",
            "       *",
            " ****** ",
            "       *",
            "       *",
            "*      *",
            " ****** ",
        },
        { // 4
            "    **  ",
            "   * *  ",
            "  *  *  ",
            " *   *  ",
            "********",
            "     *  ",
            "     *  ",
            "     *  ",
        },
        { // 5
            "********",
            "*       ",
            "*       ",
            "******* ",
            "       *",
            "       *",
            "       *",
            "******* ",
        },
        { // 6
            "  ***** ",
            " *      ",
            "*       ",
            "******* ",
            "*      *",
            "*      *",
            "*      *",
            " ****** ",
        },
        { // 7
            "********",
            "*      *",
            "*      *",
            "      * ",
            "     *  ",
            "    *   ",
            "    *   ",
            "    *   ",
        },
        { // 8
            " ****** ",
            "*      *",
            "*      *",
            " ****** ",
            "*      *",
            "*      *",
            "*      *",
            " ****** ",
        },
        { // 9
            " ****** ",
            "*      *",
            "*      *",
            "*      *",
            " ****** ",
            "     *  ",
            "    *   ",
            "   *    ",
        },
    };

    static const char *const dash[CHAR_H] = {
        "        ",
        "        ",
        "        ",
        "        ",
        " ****** ",
        "        ",
        "        ",
        "        ",
    };

    static const char *const colon[CHAR_H] = {
        "        ",
        "        ",
        "   **   ",
        "   **   ",
        "        ",
        "   **   ",
        "   **   ",
        "        ",
    };

    static const char *const blank[CHAR_H] = {
        "        ",
        "        ",
        "        ",
        "        ",
        "        ",
        "        ",
        "        ",
        "        ",
    };

    if (ch >= '0' && ch <= '9') {
        return digits[ch - '0'];
    }
    if (ch == '-') {
        return dash;
    }
    if (ch == ':') {
        return colon;
    }
    return blank;
}

static void handle_quit(int sig)
{
    (void)sig;
    g_quit = 1;
}

static void handle_refresh(int sig)
{
    (void)sig;
    g_refresh = 1;
}

static void draw_glyph(int base_y, int base_x, char ch)
{
    const char *const *glyph = get_glyph(ch);
    const chtype fg = ' ' | COLOR_PAIR(PAIR_DIGIT) | A_BOLD | A_REVERSE;
    const chtype bg = ' ' | COLOR_PAIR(PAIR_BG);

    for (int y = 0; y < CHAR_H; y++) {
        for (int x = 0; x < CHAR_W; x++) {
            mvaddch(base_y + y, base_x + x, glyph[y][x] == '*' ? fg : bg);
        }
    }
}

static void draw_text(int row, int start_col, const char *text)
{
    for (int i = 0; text[i] != '\0'; i++) {
        draw_glyph(row * CELL_H, (start_col + i) * CELL_W, text[i]);
    }
}

static void draw_clock(const struct timespec *now)
{
    struct tm tm_buf;
    char date_str[16];
    char time_str[16];

    localtime_r(&now->tv_sec, &tm_buf);
    strftime(date_str, sizeof(date_str), "%Y-%m-%d", &tm_buf);
    strftime(time_str, sizeof(time_str), "%T", &tm_buf);

    draw_text(0, 0, date_str); // 1行目: YYYY-MM-DD
    draw_text(1, 2, time_str); // 2行目: HH:MM:SS (右寄せ)
    refresh();

    // 描画完了後の時刻をマイクロ秒まで右下に表示
    struct timespec after;
    char sub_str[32];
    clock_gettime(CLOCK_REALTIME, &after);
    localtime_r(&after.tv_sec, &tm_buf);

    size_t len = strftime(sub_str, sizeof(sub_str), "%Y-%m-%d %T", &tm_buf);
    snprintf(sub_str + len, sizeof(sub_str) - len, ".%06ld", after.tv_nsec / 1000L);

    int sub_y = CELL_H * 2 - SPACE_Y;
    int sub_x = CELL_W * 10 - (int)strlen(sub_str) - SPACE_X - 1;
    attrset(COLOR_PAIR(PAIR_BG));
    mvprintw(sub_y, sub_x, "%s", sub_str);
    refresh();
}

static struct timespec calc_wait_until_next_sec(const struct timespec *now)
{
    struct timespec wait;
    long remain_ns = 1000000000L - now->tv_nsec;

    wait.tv_sec  = remain_ns / 1000000000L;
    wait.tv_nsec = remain_ns % 1000000000L;
    return wait;
}

static void init_ui(void)
{
    initscr();
    cbreak();
    noecho();
    curs_set(0);
    nodelay(stdscr, TRUE);

    start_color();
    init_pair(PAIR_DIGIT, COLOR_GREEN, COLOR_BLACK);  // 文字の色 (前景色のみ有効)
    init_pair(PAIR_BG,    COLOR_WHITE, COLOR_YELLOW); // 背景の色と下の時刻の色

    bkgd(' ' | COLOR_PAIR(PAIR_BG));
    clear();
    refresh();
}

static void init_signals(sigset_t *orig_mask)
{
    struct sigaction sa;
    memset(&sa, 0, sizeof(sa));
    sigemptyset(&sa.sa_mask);

    // Ctrl+C / SIGTERM で終了
    sa.sa_handler = handle_quit;
    sigaction(SIGINT,  &sa, NULL);
    sigaction(SIGTERM, &sa, NULL);

    // Ctrl+\ で即時再描画
    sa.sa_handler = handle_refresh;
    sigaction(SIGQUIT, &sa, NULL);

    // pselect() 待機中のみシグナルを受け付けるためブロックしておく
    sigset_t block_mask;
    sigemptyset(&block_mask);
    sigaddset(&block_mask, SIGINT);
    sigaddset(&block_mask, SIGTERM);
    sigaddset(&block_mask, SIGQUIT);
    sigprocmask(SIG_BLOCK, &block_mask, orig_mask);
}

int main(void)
{
    sigset_t orig_mask;
    init_signals(&orig_mask);
    init_ui();

    bool need_draw = true;

    while (!g_quit) {
        struct timespec now;
        clock_gettime(CLOCK_REALTIME, &now);

        if (need_draw || g_refresh) {
            draw_clock(&now);
            clock_gettime(CLOCK_REALTIME, &now);
            need_draw = false;
            g_refresh = 0;
        }

        // 次の秒丁度まで待機しつつ、キー入力とシグナルを監視
        struct timespec wait = calc_wait_until_next_sec(&now);
        fd_set rfds;
        FD_ZERO(&rfds);
        FD_SET(STDIN_FILENO, &rfds);

        int ret = pselect(STDIN_FILENO + 1, &rfds, NULL, NULL, &wait, &orig_mask);
        if (ret < 0) {
            if (errno == EINTR) {
                continue;
            }
            break;
        }

        if (ret == 0) {
            need_draw = true;
            continue;
        }

        if (FD_ISSET(STDIN_FILENO, &rfds)) {
            int ch;
            while ((ch = getch()) != ERR) {
                if (ch == 'q') {
                    g_quit = 1;
                    break;
                }
            }
        }
    }

    endwin();
    return 0;
}
