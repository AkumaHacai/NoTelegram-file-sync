use super::*;

fn disk(volume: u64, name: &str, free: u64) -> Disk {
    Disk {
        volume,
        name: name.into(),
        free,
    }
}

#[test]
fn same_physical_volume_includes_plaintext_and_tdlib_overlap_without_double_counting() -> Result<()>
{
    // At the second download the first 10+16 bytes and two 40-byte copies
    // coexist. Adding the two independent maxima would overstate this peak.
    let need = Need::default().prepend(40, 39)?.prepend(10, 16)?;
    assert_eq!(
        need,
        Need {
            transfer: 50,
            cache: 90,
            output: 55,
            combined: 106
        }
    );
    let shared = Space::new(disk(1, "C:", 106), disk(1, "X:", 105), need);
    assert!(!shared.ready);
    assert_eq!(shared.disks.len(), 1);
    assert_eq!(shared.disks[0].role, "both");
    assert_eq!(shared.disks[0].shortfall, 1);
    assert!(shared.require().is_err());
    Space::new(disk(1, "C:", 106), disk(1, "C:", 106), need).require()?;
    let next = Need::default().prepend(40, 39)?;
    let writing = need.after_download(next)?;
    assert_eq!(
        writing,
        Need {
            transfer: 40,
            cache: 80,
            output: 55,
            combined: 96
        }
    );
    assert!(
        Space::new(disk(1, "C:", 95), disk(1, "C:", 95), writing)
            .require()
            .is_err()
    );
    let final_write = next.after_download(Need::default())?;
    assert_eq!(
        final_write,
        Need {
            output: 39,
            combined: 39,
            ..Need::default()
        }
    );
    Ok(())
}

#[test]
fn different_volumes_report_the_specific_deficit_and_recheck_free_bytes() -> Result<()> {
    let need = Need::default().prepend(10, 75)?.prepend(20, 50)?;
    let check = |cache, output| Space::new(disk(1, "C:", cache), disk(2, "D:", output), need);
    let ok = check(40, 125);
    assert!(ok.ready);
    assert_eq!(ok.disks.len(), 2);
    assert_eq!(ok.disks[0].required, 40);
    assert_eq!(ok.disks[1].required, 125);
    for (free_cache, free_output, shortfall) in
        [(39, 125, [1, 0]), (40, 120, [0, 5]), (38, 121, [2, 4])]
    {
        let changed = check(free_cache, free_output);
        assert!(!changed.ready);
        let mut reply = json!({});
        report_failure(&changed.require().unwrap_err(), &mut reply);
        assert_eq!(reply["restoreFailure"], "space");
        let disks = &reply["space"]["disks"];
        assert_eq!(disks[0]["disk"], "C:");
        assert_eq!(disks[1]["disk"], "D:");
        for i in [0, 1] {
            assert_eq!(disks[i]["shortfall"], shortfall[i]);
        }
    }
    Ok(())
}

#[test]
fn stored_volumes_empty_trees_and_checked_arithmetic() -> Result<()> {
    let cached = Need::default().prepend(0, 200)?;
    assert_eq!(
        cached,
        Need {
            output: 200,
            combined: 200,
            ..Need::default()
        }
    );
    Space::new(disk(1, "C:", 0), disk(2, "D:", 200), cached).require()?;
    Space::new(disk(1, "C:", 0), disk(1, "C:", 0), Need::default()).require()?;
    assert!(cached.prepend(u64::MAX, 0).is_err());
    assert!(cached.prepend(0, u64::MAX).is_err());
    Ok(())
}
