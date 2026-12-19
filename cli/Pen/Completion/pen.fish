# Fish completion for pen, printed by pen completion fish.
#
# It runs in your shell on each Tab. It never evaluates what was typed or what pen printed, and it runs the pen on
# PATH, not the word typed: ./pen may be anything.

function __pen_complete
    # The words before the cursor's, then that word up to the cursor, without the quote it's still open in.
    set -l words (commandline -opc)
    set -e words[1]
    set -l word (commandline -ct | string replace -r '^["\']' '')
    set -l lines (command pen completion query -- $words "$word" 2>/dev/null </dev/null)

    # Each line is a word, a tab and its description, as fish takes them.
    if set -q lines[2]
        printf '%s\n' $lines[2..-1]
    else if test "$lines[1]" = files
        # The word keeps its opening quote here: without it a ; or && in the word starts a command of its own, and
        # fish then runs that command's completion on the host.
        __fish_complete_path (commandline -ct | string collect)
    end
end

complete -c pen -f -a '(__pen_complete)'
