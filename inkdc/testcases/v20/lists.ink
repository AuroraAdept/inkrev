LIST tone = (soft) = 2, medium, (loud) = 9
LIST signal = (soft) = 4, bright
VAR mixed = (tone.soft, signal.bright)

~ SEED_RANDOM(73)
~ temp reserve = tone()
~ temp from_number = tone(3)
~ temp ranged = LIST_RANGE(LIST_ALL(tone), 2, 9)
~ temp picked = LIST_RANDOM(ranged)
Picked {picked}. Initial {tone}.
Number {LIST_VALUE(from_number)}.
Counts {LIST_COUNT(reserve)}, {LIST_COUNT(mixed)}.
-> END
