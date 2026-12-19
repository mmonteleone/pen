# Bash completion for pen, printed by pen completion bash.
#
# It runs in your shell on each Tab, so it works in macOS's bash 3.2 and whatever options are set, and it never
# evaluates what was typed or what pen printed. It runs the pen on PATH, not the word typed: ./pen may be anything.

_pen_complete() {
    local rest=${COMP_LINE:0:COMP_POINT} before piece previous head='' out line candidate fallback='' tab=$'\t'
    local i count=0
    local -a words
    words=('')
    COMPREPLY=()

    # A redirection's file isn't pen's argument: an empty reply has bash complete file names.
    if [[ $COMP_CWORD -gt 0 ]]; then
        previous=${COMP_WORDS[COMP_CWORD - 1]}
        if [[ $previous == *[\<\>] || $previous == *[\<\>][\|\&] ]]; then
            return 0
        fi
    fi

    # Bash 4 and later split words at : and = too (go:1 is three), so the ones with nothing between them on the line
    # are joined again. The last word ends at the cursor.
    for ((i = 0; i <= COMP_CWORD; i++)); do
        before=$rest
        while [[ $rest == [[:space:]]* ]]; do
            rest=${rest#?}
        done
        if [[ $i -gt 0 && $rest != "$before" ]]; then
            count=$((count + 1))
            words[count]=''
        fi
        piece=${COMP_WORDS[i]}
        if [[ $i -eq $COMP_CWORD ]]; then
            piece=$rest
            # The quote a word is still open in isn't part of it.
            if [[ $piece == [\"\']* ]]; then
                piece=${piece#?}
            fi
        fi
        rest=${rest#"$piece"}
        words[count]=${words[count]}$piece
    done
    if [[ $count -eq 0 ]]; then
        return 0
    fi

    # Bash replaces only what's after its last word break, its $2, so candidates go without what's before that.
    if [[ ${words[count]} == *"$2" ]]; then
        head=${words[count]%"$2"}
    fi
    # Bash 3.2 joins a slice like "${words[@]:1}" into one word when IFS doesn't start with a space, so pen's own
    # name goes by unset rather than a slice.
    unset 'words[0]'
    out=$(command pen completion query -- "${words[@]}" 2>/dev/null </dev/null) || out=''
    while IFS= read -r line; do
        candidate=${line%%"$tab"*}
        if [[ -z $fallback ]]; then
            fallback=${candidate:-files}
        elif [[ $candidate == "$head"* ]]; then
            COMPREPLY+=("${candidate#"$head"}")
        fi
    done <<< "$out"

    # An empty reply has bash complete file names. Bash 3.2 has no compopt to turn that off with.
    if [[ $fallback == none ]] && type compopt >/dev/null 2>&1; then
        compopt +o default 2>/dev/null || :
    fi
    return 0
}

complete -o default -F _pen_complete pen
