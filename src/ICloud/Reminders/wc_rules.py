"""Round-trip CloudKit recurrence selectors. Leave unrecognised rules in place."""
import re
from pyicloud.services.reminders._recurrence import (
    decode_days_of_week, decode_int_selector, encode_days_of_week_field, encode_int_selector_field,
)
from pyicloud.services.reminders.models.domain import RecurrenceDayOfWeek
from wc_session import Failure

FREQUENCIES = ("DAILY", "WEEKLY", "MONTHLY", "YEARLY", "HOURLY")
DAYS = ("SU", "MO", "TU", "WE", "TH", "FR", "SA")
SELECTORS = {"BYMONTHDAY": ("DaysOfTheMonth", 31), "BYMONTH": ("MonthsOfTheYear", 12),
             "BYWEEKNO": ("WeeksOfTheYear", 53), "BYYEARDAY": ("DaysOfTheYear", 366),
             "BYSETPOS": ("SetPositions", 366)}
KNOWN = {"Reminder", "Frequency", "Interval", "OccurrenceCount", "FirstDayOfTheWeek",
         "DaysOfTheWeek", "Imported", "Deleted", "ResolutionTokenMap", "CreationDate", "LastModifiedDate",
         *(name for name, _ in SELECTORS.values())}


def check(value):
    if not value:
        raise Failure("repeat")


def parts(value):
    check(isinstance(value, str) and 0 < len(value) <= 2048)
    data = {}
    for pair in value.split(";"):
        key, _, raw = pair.partition("=")
        check(raw and key not in data and key in {"FREQ", "INTERVAL", "COUNT", "BYDAY", *SELECTORS})
        data[key] = raw
    freq = data.get("FREQ")
    check(freq in FREQUENCIES)
    check(not ("BYMONTHDAY" in data and freq == "WEEKLY"))
    check(not {"BYWEEKNO", "BYYEARDAY"}.intersection(data) or freq == "YEARLY")
    check("BYSETPOS" not in data or {"BYDAY", "BYMONTHDAY", "BYMONTH", "BYWEEKNO", "BYYEARDAY"}.intersection(data))
    for key in ("INTERVAL", "COUNT"):
        if key in data:
            check(re.fullmatch("[1-9][0-9]{0,8}", data[key]))
    for key, (_, limit) in SELECTORS.items():
        if key in data:
            values = data[key].split(",")
            check(len(values) == len(set(values)))
            check(all(re.fullmatch("-?[1-9][0-9]{0,2}", v) and abs(int(v)) <= limit and
                      (key != "BYMONTH" or int(v) > 0) for v in values))
    if "BYDAY" in data:
        days = data["BYDAY"].split(",")
        check(len(days) == len(set(days)))
        for day in days:
            check(day[-2:] in DAYS)
            if len(day) > 2:
                check(freq in ("MONTHLY", "YEARLY") and "BYWEEKNO" not in data and
                      re.fullmatch("[1-9][0-9]?", day[:-2]) and int(day[:-2]) <= 53)
    return data


def describe(record):
    f = record.fields
    if set(f) - KNOWN or not record.recordChangeTag:
        return None
    try:
        frequency = f.get_value("Frequency")
        check(type(frequency) is int and 0 <= frequency < len(FREQUENCIES))
        out = ["FREQ=" + FREQUENCIES[frequency]]
        interval, count = f.get_value("Interval"), f.get_value("OccurrenceCount")
        if interval not in (None, 1):
            out.append("INTERVAL=" + str(interval))
        raw = f.get_value("DaysOfTheWeek")
        days = decode_days_of_week(raw) if raw is not None else []
        if days:
            out.append("BYDAY=" + ",".join((str(d.week_number) if d.week_number else "") +
                                             DAYS[d.day_of_the_week - 1] for d in days))
        for key, (name, _) in SELECTORS.items():
            raw = f.get_value(name)
            values = decode_int_selector(raw) if raw is not None else []
            if values:
                out.append(key + "=" + ",".join(map(str, values)))
        if count not in (None, 0):
            out.append("COUNT=" + str(count))
        result = ";".join(out)
        parts(result)
        return result
    except (ValueError, KeyError, TypeError, OverflowError, Failure):
        return None


def fields(value):
    data = parts(value)
    days = [RecurrenceDayOfWeek(day_of_the_week=DAYS.index(d[-2:]) + 1, week_number=int(d[:-2] or 0))
            for d in data.get("BYDAY", "").split(",") if d]
    def number(i):
        return {"type": "INT64", "value": int(i)}
    result = dict(Frequency=number(FREQUENCIES.index(data["FREQ"])), Interval=number(data.get("INTERVAL", 1)),
                  OccurrenceCount=number(data.get("COUNT", 0)), DaysOfTheWeek=encode_days_of_week_field(days))
    for key, (name, _) in SELECTORS.items():
        result[name] = encode_int_selector_field([int(v) for v in data.get(key, "").split(",") if v])
    # An existing first-day convention belongs to the device. Never guess or reset it.
    return result
