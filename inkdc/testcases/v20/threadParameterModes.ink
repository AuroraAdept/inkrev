VAR amount = 0
-> start

=== forward(-> destination, ref total) ===
~ total = total + 2
-> destination

=== start ===
<- forward(-> finish, amount)
-> DONE

=== finish ===
Collected {amount} markers.
* [Record the count]
    -> DONE
