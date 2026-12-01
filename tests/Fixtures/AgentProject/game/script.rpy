define e = Character("Ember")
define m = Character("Mira")
default player_name = "Guest"

label start:
    scene bg lobby
    e "Welcome, [player_name]."
    menu:
        "Garden":
            call garden
        "Stay":
            m "{i}Wait.{/i}"
    jump exit_hall

screen notes():
    text "Notice board"
    textbutton _("Garden") action Return()
    text ("Room " + player_name)

image bg lobby = Solid("#274054")
image bg garden = Solid("#345b46")
