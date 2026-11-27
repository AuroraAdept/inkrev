VAR visits = 0
-> checkpoint

=== checkpoint ===
~ visits = visits + 1
{ visits > 1:
    You recognise the sign.
- else:
    First visit.
}
+ { visits < 2 } [Look again] -> checkpoint
* [Finish] -> END
