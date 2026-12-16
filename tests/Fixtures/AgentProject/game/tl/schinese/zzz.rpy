# 用户维护区，验证审阅和回滚后仍然保留。
define config.window = "auto"

# RLS-ZZZ-BEGIN DEFAULTLANGUAGE
define config.default_language = "schinese"
# RLS-ZZZ-END DEFAULTLANGUAGE

# RLS-ZZZ-BEGIN REPLACEMENTRULES
init python:
    def rls_fixture_replace(s):
        s = s.replace("Lobby", "大厅")
        return s
# RLS-ZZZ-END REPLACEMENTRULES
