VAR note = "First \"light\" and \{signal\}"
VAR precision = 0.0000005
~ temp reading = -MAX(CEILING(1.2), 2)
State {"note {note}: {reading}"}.
Precision is {precision}.
-> END
