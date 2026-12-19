#compdef pen
# Zsh completion for pen, printed by pen completion zsh.
#
# It runs in your shell on each Tab. It never evaluates what was typed or what pen printed, and it runs the pen on
# PATH, not the word typed: ./pen may be anything. Zsh's completion system calls it with its own options set, whatever
# yours are.

_pen() {
    local fallback line word
    local -a lines candidates

    # The words before the cursor's, without their quoting, then that word up to the cursor.
    lines=("${(@f)$(command pen completion query -- "${(@Q)words[2,CURRENT-1]}" "${(Q)PREFIX}" 2>/dev/null </dev/null)}")
    fallback=${lines[1]}
    for line in "${(@)lines[2,-1]}"; do
        # _describe takes word:description, with \ escaping the next character.
        line=${line//\\/\\\\}
        word=${line%%$'\t'*}
        candidates+=("${word//:/\\:}${${line#"$word"}/#$'\t'/:}")
    done

    if (( $#candidates )); then
        _describe -t pen-words 'pen' candidates
    # _files would run a command substitution typed before a slash.
    elif [[ $fallback == files && $PREFIX$SUFFIX != *(\`|\$*\()* ]]; then
        _files
    else
        return 1
    fi
}

# Zsh loads this file as _pen itself when it finds it on fpath, or it's sourced after compinit.
if [[ ${funcstack[1]-} == _pen ]]; then
    _pen "$@"
else
    compdef _pen pen
fi
