#pragma once

enum FixtureFault {
    fixture_partial_header = 101,
    fixture_partial_body,
    fixture_bad_version,
    fixture_bad_id,
    fixture_disconnect
};
