EXTERNAL notify(code, message)
VAR total = 0

~ notify(7, "start")
~ notify(8, "again")
~ temp received = notify(9, "value {total}")
~ total = received + 2
~ increase()
~ temp after_call = total + 1
Value is {after_call}.
-> END

=== function increase ===
~ total = total + 1
~ return
