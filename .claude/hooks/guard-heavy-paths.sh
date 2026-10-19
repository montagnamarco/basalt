#!/usr/bin/env bash
# PreToolUse hook for Bash. The deny rules in .claude/settings.json stop the
# Read tool from opening dependency and build folders, but `cat`, `find` or a
# `grep -r` would still pour them into the context: one listing of a
# dependency folder alone is thousands of lines.
#
# The command line is split into simple commands. A reading command (cat,
# head, find, ...) is rejected when one of its own path arguments lies inside
# one of those folders; `grep -r`, `ls -R` and `tree` are always rejected in
# favour of `rg`, which honours .gitignore and .ignore. Builds, tests, git,
# deletions and redirections pass, and words in commit messages or patterns
# are never mistaken for paths.
# Exit code 2 rejects the call and shows stderr to the model.
#
# The same script serves every repository; only the three lists below change,
# matched case-insensitively against "/<path>/".

# --- Repository-specific lists -------------------------------------------
heavy_files='\.(nupkg|vsix)/$|/\.env(\.[^/]*)?/$'
heavy_folders='/(node_modules|\.intellijPlatform|\.gradle|TestResults|bin|obj|vendor|artifacts)/'
heavy_paths='/extensions/[^/]+/(server|out)/|/rider-vbrazor/build/'
# -------------------------------------------------------------------------

input=$(cat)

# Extract tool_input.command without jq, which Windows machines may lack.
command_line=$(printf '%s' "$input" | sed -nE 's/.*"command"[[:space:]]*:[[:space:]]*"(([^"\\]|\\.)*)".*/\1/p')
[ -z "$command_line" ] && exit 0

# A heredoc body is data being written, not a path being read.
command_line=${command_line%%<<*}

# Turn Windows separators, JSON-escaped newlines and quotes into plain forms.
# Separators go first: in `\\node_modules` the `\\n` must not become a newline.
command_line=$(printf '%s' "$command_line" | sed -e 's/\\\\/\//g' -e 's/\\n/;/g' -e 's/\\"/"/g')

# Windows and default macOS file systems ignore case: Bin is bin.
shopt -s nocasematch

is_heavy_path() {
    # Paths are matched relative to the project root, so a list entry such as
    # '^/vendor/' means the top-level vendor folder and not lang/vendor.
    local relative=${1#"$CLAUDE_PROJECT_DIR"/}
    relative=${relative#./}
    local path="/$relative/"

    # Templates such as .env.example hold no secrets and are meant to be edited.
    [[ "$path" =~ /\.env[^/]*\.(example|sample|dist|template)/$ ]] && return 1
    [[ "$path" =~ $heavy_files ]] && return 0
    [[ "$path" =~ $heavy_folders ]] && return 0
    [[ "$path" =~ $heavy_paths ]] && return 0
    return 1
}

# Prints "blocked" when one simple command reads a heavy folder.
check_simple_command() {
    local program=${1##*/}
    shift

    local recursive=no
    local skip_pattern=no
    local stop_at_first_option=no

    case "$program" in
        cat | head | tail | less | more | bat | wc | strings | xxd | od) ;;
        tree)
            echo blocked
            return
            ;;
        find)
            # Leading symlink options come before the start paths.
            while [ $# -gt 0 ]; do
                case "$1" in
                    -L | -H | -P) shift ;;
                    *) break ;;
                esac
            done
            stop_at_first_option=yes
            ;;
        ls)
            for argument in "$@"; do
                case "$argument" in
                    --recursive | -[!-]*R* | -R*) echo blocked; return ;;
                esac
            done
            # A flat listing is short, even of bin or obj.
            return
            ;;
        grep | egrep | fgrep)
            # Recursive grep ignores .gitignore and walks bin, obj and node_modules.
            for argument in "$@"; do
                case "$argument" in
                    --recursive | --dereference-recursive | -[!-]*[rR]* | -[rR]*) echo blocked; return ;;
                esac
            done
            skip_pattern=yes
            ;;
        rg)
            for argument in "$@"; do
                case "$argument" in
                    --no-ignore* | -u | -uu | -uuu) recursive=yes ;;
                esac
            done
            [ "$recursive" = yes ] || return
            skip_pattern=yes
            ;;
        *) return ;;
    esac

    local takes_value=no

    for argument in "$@"; do
        if [ "$takes_value" = yes ]; then
            takes_value=no
            continue
        fi

        case "$argument" in
            -e | --regexp | -f | --file)
                # A pattern or pattern file for grep and rg; for cat or tail
                # these are plain flags and the next word is still a path.
                case "$program" in
                    grep | egrep | fgrep | rg)
                        skip_pattern=no
                        takes_value=yes
                        ;;
                esac
                continue
                ;;
            -m | -A | -B | -C | -g | -t | --max-count | --glob | --type)
                # grep and rg options whose value would otherwise be read as
                # the pattern or a path.
                [ "$stop_at_first_option" = yes ] && return
                case "$program" in
                    grep | egrep | fgrep | rg) takes_value=yes ;;
                esac
                continue
                ;;
            -n | -c)
                # head and tail take a count; for grep these are plain flags.
                case "$program" in
                    head | tail) takes_value=yes ;;
                esac
                continue
                ;;
            -* | '!')
                [ "$stop_at_first_option" = yes ] && return
                continue
                ;;
        esac

        if [ "$skip_pattern" = yes ]; then
            skip_pattern=no
            continue
        fi

        if is_heavy_path "$argument"; then
            echo blocked
            return
        fi
    done
}

# Quoted text with a space is prose (a commit message, an echo, a pattern),
# never a path to check: replace it with one placeholder word so that
# "Keep icons visible (tree view)" is not split into a `tree` command.
command_line=$(printf '%s' "$command_line" | sed -E -e 's/"[^"]* [^"]*"/QUOTED/g' -e "s/'[^']* [^']*'/QUOTED/g")

# One simple command per line: drop redirection targets, then split on
# ; & | and on command substitutions and subshells, so `$(cat x)` and
# `(cd a; cat x)` are checked like plain commands.
simple_commands=$(printf '%s' "$command_line" \
    | sed -E -e 's/[0-9]*>>?[[:space:]]*[^[:space:];&|)]+//g' -e 's/[;&|`()]+|\$\(/\
/g')

set -f
while IFS= read -r simple_command; do
    simple_command=$(printf '%s' "$simple_command" | tr -d "\"'$")
    # shellcheck disable=SC2086 # word splitting is the point here
    set -- $simple_command

    # Skip VAR=value assignments, shell keywords and wrappers such as `sudo`,
    # and the options of `xargs`, so the program that actually reads is checked.
    while [ $# -gt 0 ]; do
        case "$1" in
            *=* | sudo | time | command | env | nohup | exec) shift ;;
            do | then | else | if | while | until | '!' | '{' | '}') shift ;;
            xargs)
                shift
                while [ $# -gt 0 ]; do
                    case "$1" in
                        -I | -n | -P | -L | -d | -s | -E) shift 2 ;;
                        -*) shift ;;
                        *) break ;;
                    esac
                done
                ;;
            *) break ;;
        esac
    done
    [ $# -eq 0 ] && continue

    if [ "$(check_simple_command "$@")" = blocked ]; then
        echo "Blocked: '$1' would read dependency, build or secret files (the lists at the top of .claude/hooks/guard-heavy-paths.sh). Read the sources instead; if one generated file is really needed, ask the user." >&2
        exit 2
    fi
done <<EOF
$simple_commands
EOF

exit 0
