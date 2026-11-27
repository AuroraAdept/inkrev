VAR ready = false
-> counter

=== counter ===
* [Read the timetable]
    ++ [Read it again]
       ~ ready = true
    ++ { not ready } ->
    -- The clerk is ready.
* [Exit] -> END
- (checkout) You can check out here.
-> END
