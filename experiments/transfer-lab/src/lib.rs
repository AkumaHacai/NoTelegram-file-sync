//! Offline experiment. Sizes include framing and authentication overhead.

pub const FREE_CAP: u64 = 1_990_000_000;
pub const PREMIUM_CAP: u64 = 3_990_000_000;
pub const DEFAULT_TARGET: u64 = 256 * 1024 * 1024;
pub const BLOCK: usize = 4 * 1024 * 1024;

pub fn volume_cap(premium: bool, target: u64, transport_limit: Option<u64>) -> u64 {
    let policy = if premium { PREMIUM_CAP } else { FREE_CAP };
    target.min(policy).min(transport_limit.unwrap_or(u64::MAX))
}

#[derive(Debug, PartialEq, Eq)]
pub enum Placement {
    Append,
    StartNewVolume,
    TooLarge,
}

/// 'used' excludes per-volume overhead. Reserve header and trailer even on rollover.
pub fn place(cap: u64, overhead: u64, used: u64, record: u64) -> Placement {
    let Some(budget) = cap.checked_sub(overhead) else {
        return Placement::TooLarge;
    };
    if record > budget {
        Placement::TooLarge
    } else if used > budget - record {
        Placement::StartNewVolume
    } else {
        Placement::Append
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use Placement::*;

    #[test]
    fn account_and_transport_limits() {
        assert_eq!(volume_cap(true, u64::MAX, None), 3_990_000_000);
        assert_eq!(volume_cap(false, PREMIUM_CAP, None), 1_990_000_000);
        assert_eq!(volume_cap(true, DEFAULT_TARGET, None), DEFAULT_TARGET);
        assert_eq!(volume_cap(true, DEFAULT_TARGET, Some(99)), 99);
        assert_eq!(volume_cap(false, DEFAULT_TARGET, Some(0)), 0);
    }

    #[test]
    fn final_byte_and_rollover() {
        for cap in [DEFAULT_TARGET, FREE_CAP, PREMIUM_CAP] {
            let used = cap - 128 - 40;
            assert_eq!(place(cap, 128, used, 40), Append);
            assert_eq!(place(cap, 128, used, 41), StartNewVolume);
            assert_eq!(place(cap, 128, 0, cap - 127), TooLarge);
        }
    }

    #[test]
    fn cannot_wrap() {
        assert_eq!(place(0, 1, 0, 1), TooLarge);
        assert_eq!(place(u64::MAX, 1, u64::MAX - 2, 8), StartNewVolume);
        assert_eq!(place(u64::MAX, 1, 0, u64::MAX), TooLarge);
    }
}
