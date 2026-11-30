label garden:
    scene bg garden
    m "{i}Wait.{/i}"
    if player_name:
        e "Found you."
    else:
        e "Who is there?"
    return

label exit_hall:
    return
