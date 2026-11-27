VAR open = true
VAR ticket = 1
-> entry

=== entry ===
{
- open:
    The desk is open.
- else:
    The clerk will return.
}
{ ticket:
- 1: The ticket is valid.
- else: Ask for assistance.
}
-> END
