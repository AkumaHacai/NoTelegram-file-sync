//! Simulate seeking by an external index. No encryption or transport in this test.
use std::ops::Range;
use transfer_lab::{Placement, place};

struct Entry {
    volume: usize,
    range: Range<usize>,
    raw_len: usize,
    compressed: bool,
}

fn pack(blocks: &[&[u8]], cap: u64) -> (Vec<Vec<u8>>, Vec<Entry>) {
    let mut volumes = vec![vec![]];
    let mut index = vec![];
    for &block in blocks {
        let packed = zstd::bulk::compress(block, 1).unwrap();
        let compressed = packed.len() < block.len();
        let data = if compressed { &packed[..] } else { block };
        let used = volumes.last().unwrap().len();
        match place(cap, 0, used as u64, data.len() as u64) {
            Placement::StartNewVolume => volumes.push(vec![]),
            Placement::Append => {}
            Placement::TooLarge => panic!("test block does not fit"),
        }
        let volume = volumes.len() - 1;
        let start = volumes[volume].len();
        volumes[volume].extend_from_slice(data);
        index.push(Entry {
            volume,
            range: start..volumes[volume].len(),
            raw_len: block.len(),
            compressed,
        });
    }
    (volumes, index)
}

fn read_block(volumes: &[Vec<u8>], entry: &Entry) -> Option<Vec<u8>> {
    let bytes = volumes.get(entry.volume)?.get(entry.range.clone())?;
    let data = if entry.compressed {
        zstd::bulk::decompress(bytes, entry.raw_len).ok()?
    } else {
        bytes.to_vec()
    };
    (data.len() == entry.raw_len).then_some(data)
}

#[test]
fn seek_after_rollover_without_first_volume_or_previous_frame() {
    let first: Vec<u8> = (0..128).collect();
    let text = vec![b'x'; 4096];
    let blocks: &[&[u8]] = &[&first, b"abc", &text, b"tail"];
    let (mut volumes, index) = pack(blocks, 128);
    assert_eq!(volumes.len(), 2);
    assert!(!index[0].compressed);
    assert!(index[2].compressed);
    assert!(index[2].range.start > 0);
    for (entry, expected) in index.iter().zip(blocks) {
        assert_eq!(read_block(&volumes, entry).unwrap(), *expected);
    }
    volumes[0].clear();
    volumes[1][0..3].fill(0);
    assert!(read_block(&volumes, &index[0]).is_none());
    assert_eq!(read_block(&volumes, &index[2]).unwrap(), text);
    volumes[1].pop();
    assert!(read_block(&volumes, &index[3]).is_none());
}
