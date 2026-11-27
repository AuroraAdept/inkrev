VAR count = 0
-> board

=== board ===
The sign-in sheet is on the board.
* [Leave now] -> END
* [Log one entry]
    ~ count = count + 1
* Record a second entry.
    ~ count = count + 2
- The sheet records {count}.
-> END
