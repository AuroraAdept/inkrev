VAR inkrev_choice_1 = 11
VAR saved = -> museum.entrance.counter
-> museum

=== museum ===
= entrance
* [Take a ticket] -> counter
+ (counter) Ask for[ current] information.
    This desk has been visited {counter} times.
    Last visit was {TURNS_SINCE(-> counter)} turns ago.
    ~ inkrev_choice_1 = inkrev_choice_1 + 1
    -> END
* [Use the bookmark] -> saved
- -> END
