#include "../src/core/native_settings_ini.h"

#include <cstdio>

int main()
{
    using akvr::native_settings::update_ini;

    if (update_ini("hand_pose=123\r\ndlss= 2 ; quality\r\nfirst_person=1\r\ndlss=4\r\n", "dlss", 3) !=
        "hand_pose=123\r\ndlss=3 ; quality\r\nfirst_person=1\r\ndlss=3\r\n") {
        std::fputs("DLSS update changed other keys or left a duplicate\n", stderr);
        return 1;
    }
    if (update_ini(";first_person=1\nfirst_person=1\nfirst_person_extra=7", "first_person", 0) !=
        ";first_person=1\nfirst_person=0\nfirst_person_extra=7") {
        std::fputs("First-person update changed a comment or another key\n", stderr);
        return 1;
    }
    if (update_ini("cape_preset=2\r\narms=1", "first_person", 1) != "cape_preset=2\r\narms=1\r\nfirst_person=1\r\n") {
        std::fputs("Missing setting was not appended with the existing line ending\n", stderr);
        return 1;
    }
    return 0;
}
